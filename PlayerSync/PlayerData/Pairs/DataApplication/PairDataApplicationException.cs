
namespace MareSynchronos.PlayerData.Pairs;

public enum PairDataExceptionReason
{
    CombatOrPerformance,
    GposeOrCutscene,
    InvalidCharacterState,
    ApplicationTaskRunning,
    ThresholdViolation,
    IpcInvocationError,
    // 1.15.6.409 (PFAF-10): files for the player are still downloading or missing; retried with backoff.
    FilesIncomplete
}

public class PairDataApplicationException : Exception
{
    public PairDataExceptionReason Reason { get; }

    public PairDataApplicationException(PairDataExceptionReason reason, string msg) : base(msg)
    {
        Reason = reason;
    }
}
