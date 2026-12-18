using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace MareSynchronos.Services.TextureCap;

/// <summary>1.15.6.442: immutable VRAM sample read by the 10 s history sampler and the stats UI.</summary>
public readonly record struct VramSnapshot(
    long TotalDedicatedBytes,
    long LocalUsageBytes,
    long LocalBudgetBytes,
    bool HasTotal,
    bool HasUsage);

/// <summary>
/// 1.15.6.442: queries the game's active DXGI adapter once for DedicatedVideoMemory (via FFXIV's D3D11 device
/// IDXGIDevice -&gt; GetAdapter, falling back to CreateDXGIFactory1 hardware enumeration) and samples
/// IDXGIAdapter3::QueryVideoMemoryInfo (LOCAL segment) at most once per 10 s sample on a background timer.
/// Never runs per frame or on the framework thread. Falls back gracefully on Wine/macOS or any failure.
/// </summary>
public sealed class DxgiVramMonitor : IDisposable
{
    private const long MinDedicatedBytes = 256L * 1024L * 1024L; // ignore 0-byte / software / tiny shared-only adapters
    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IDXGIAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private bool _initAttempted;
    private bool _disposed;
    private nint _adapter3;
    private long _dedicatedBytes;
    private VramSnapshot _lastSnapshot;

    public DxgiVramMonitor(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Last sampled VRAM snapshot (safe to read from any thread without COM calls).</summary>
    public VramSnapshot LastSnapshot
    {
        get { lock (_lock) return _lastSnapshot; }
    }

    /// <summary>
    /// Query adapter info once (if not yet initialized) and sample local VRAM usage once.
    /// Must be called from a background timer (10 s cadence), never per frame.
    /// </summary>
    public VramSnapshot Sample()
    {
        lock (_lock)
        {
            if (_disposed) return default;
            if (!_initAttempted)
            {
                _initAttempted = true;
                TryInitLocked();
            }

            if (_dedicatedBytes <= 0)
            {
                _lastSnapshot = default;
                return default;
            }

            long usage = 0, budget = 0;
            bool hasUsage = false;
            if (_adapter3 != nint.Zero)
            {
                try
                {
                    hasUsage = TryQueryLocalMemoryLocked(_adapter3, out usage, out budget);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Texture cap: DXGI QueryVideoMemoryInfo failed; disabling usage polling");
                    ReleaseAdapterLocked();
                }
            }

            _lastSnapshot = new VramSnapshot(_dedicatedBytes, usage, budget, HasTotal: true, HasUsage: hasUsage);
            return _lastSnapshot;
        }
    }

    private void TryInitLocked()
    {
        if (PSyncGpuMemory.IsWine)
        {
            _logger.LogDebug("Texture cap: Wine/macOS detected; hiding VRAM percentage");
            return;
        }

        try
        {
            if (TryInitFromGameDeviceLocked()) return;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Texture cap: DXGI adapter lookup from game D3D11 device failed; trying factory fallback");
        }

        try
        {
            TryInitFromFactoryLocked();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Texture cap: DXGI factory fallback failed; hiding VRAM percentage");
        }
    }

    /// <summary>Primary path: FFXIV's D3D11 device -&gt; IDXGIDevice -&gt; GetAdapter -&gt; GetDesc + IDXGIAdapter3.</summary>
    private unsafe bool TryInitFromGameDeviceLocked()
    {
        var dev = Device.Instance();
        if (dev == null) return false;

        nint dxgiDevice = nint.Zero;
        nint adapter = nint.Zero;
        try
        {
            // 1) Try ID3D11Device (D3D11Forwarder) -> QI(IID_IDXGIDevice)
            if (dev->D3D11Forwarder != null)
            {
                var iidDev = IID_IDXGIDevice;
                if (Marshal.QueryInterface((nint)dev->D3D11Forwarder, in iidDev, out var d) >= 0 && d != nint.Zero)
                    dxgiDevice = d;
            }

            // 2) Fallback: IDXGISwapChain -> IDXGIDeviceSubObject::GetDevice(IID_IDXGIDevice) (vtable slot 7)
            if (dxgiDevice == nint.Zero && dev->SwapChain != null && dev->SwapChain->DXGISwapChain != null)
            {
                var sc = (nint)dev->SwapChain->DXGISwapChain;
                var scVtbl = *(nint**)sc;
                var getDevice = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)scVtbl[7];
                var iidDev = IID_IDXGIDevice;
                nint d = nint.Zero;
                if (getDevice(sc, &iidDev, &d) >= 0 && d != nint.Zero)
                    dxgiDevice = d;
            }

            if (dxgiDevice == nint.Zero) return false;

            // IDXGIDevice::GetAdapter (vtable slot 7: IUnknown 0..2, IDXGIObject 3..6, GetAdapter 7)
            var dvt = *(nint**)dxgiDevice;
            var getAdapter = (delegate* unmanaged[Stdcall]<nint, nint*, int>)dvt[7];
            if (getAdapter(dxgiDevice, &adapter) < 0 || adapter == nint.Zero) return false;

            // IDXGIAdapter::GetDesc (vtable slot 8: IUnknown 0..2, IDXGIObject 3..6, EnumOutputs 7, GetDesc 8)
            var avt = *(nint**)adapter;
            var getDesc = (delegate* unmanaged[Stdcall]<nint, DXGI_ADAPTER_DESC*, int>)avt[8];
            DXGI_ADAPTER_DESC desc;
            if (getDesc(adapter, &desc) < 0) return false;

            ulong dedicated = (ulong)desc.DedicatedVideoMemory;
            if (dedicated < (ulong)MinDedicatedBytes || dedicated > long.MaxValue) return false;

            _dedicatedBytes = (long)dedicated;
            var iid3 = IID_IDXGIAdapter3;
            if (Marshal.QueryInterface(adapter, in iid3, out var a3) >= 0 && a3 != nint.Zero)
                _adapter3 = a3;
            return true;
        }
        finally
        {
            if (adapter != nint.Zero) Marshal.Release(adapter);
            if (dxgiDevice != nint.Zero) Marshal.Release(dxgiDevice);
        }
    }

    /// <summary>Fallback path: CreateDXGIFactory1 -&gt; pick hardware adapter with largest DedicatedVideoMemory.</summary>
    private unsafe bool TryInitFromFactoryLocked()
    {
        nint factory = nint.Zero;
        nint best = nint.Zero;
        try
        {
            var iid = IID_IDXGIFactory1;
            if (CreateDXGIFactory1(&iid, &factory) < 0 || factory == nint.Zero) return false;

            var fvt = *(nint**)factory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)fvt[12];
            ulong bestDedicated = 0;

            for (uint i = 0; i < 16; i++)
            {
                nint adapter = nint.Zero;
                if (enumAdapters1(factory, i, &adapter) < 0 || adapter == nint.Zero) break;

                var avt = *(nint**)adapter;
                var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DXGI_ADAPTER_DESC1*, int>)avt[10];
                DXGI_ADAPTER_DESC1 desc;
                bool keep = getDesc1(adapter, &desc) >= 0
                    && (desc.Flags & 2u) == 0 // exclude DXGI_ADAPTER_FLAG_SOFTWARE
                    && (ulong)desc.DedicatedVideoMemory > bestDedicated;
                if (keep)
                {
                    if (best != nint.Zero) Marshal.Release(best);
                    best = adapter;
                    bestDedicated = (ulong)desc.DedicatedVideoMemory;
                }
                else
                {
                    Marshal.Release(adapter);
                }
            }

            if (best == nint.Zero || bestDedicated < (ulong)MinDedicatedBytes || bestDedicated > long.MaxValue)
                return false;

            _dedicatedBytes = (long)bestDedicated;
            var iid3 = IID_IDXGIAdapter3;
            if (Marshal.QueryInterface(best, in iid3, out var a3) >= 0 && a3 != nint.Zero)
                _adapter3 = a3;
            return true;
        }
        finally
        {
            if (best != nint.Zero) Marshal.Release(best);
            if (factory != nint.Zero) Marshal.Release(factory);
        }
    }

    private static unsafe bool TryQueryLocalMemoryLocked(nint adapter3, out long usage, out long budget)
    {
        usage = 0;
        budget = 0;
        DXGI_QUERY_VIDEO_MEMORY_INFO local;
        var vtbl = *(nint**)adapter3;
        // IDXGIAdapter3::QueryVideoMemoryInfo is vtable slot 14.
        var query = (delegate* unmanaged[Stdcall]<nint, uint, int, DXGI_QUERY_VIDEO_MEMORY_INFO*, int>)vtbl[14];
        int hr = query(adapter3, 0, 0, &local); // NodeIndex = 0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL = 0
        if (hr < 0 || local.Budget == 0 || local.CurrentUsage > long.MaxValue || local.Budget > long.MaxValue)
            return false;
        usage = (long)local.CurrentUsage;
        budget = (long)local.Budget;
        return true;
    }

    private void ReleaseAdapterLocked()
    {
        if (_adapter3 != nint.Zero)
        {
            var a = _adapter3;
            _adapter3 = nint.Zero;
            try { Marshal.Release(a); } catch { /* best effort */ }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseAdapterLocked();
        }
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern unsafe int CreateDXGIFactory1(Guid* riid, nint* ppFactory);

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DXGI_ADAPTER_DESC
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }
}
