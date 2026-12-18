namespace MareSynchronos.WebAPI.Files;

/// <summary>
/// 1.15.6.427 (PFAF-28): hands a slot that was just taken from the semaphore to the waiter that was picked for it. If that waiter was
/// cancelled first (its task is already completed), nobody will ever release the slot: the holder entry is dropped and the slot is
/// given back at once.
/// 1.15.6.428: a cancelled waiter must not release another download of the same file. Forget a holder only when this waiter's sequence
/// is the one recorded for that file (see <see cref="ForgetIfHolder"/>).
/// </summary>
public static class SlotHandoff
{
    /// <returns>True when the waiter received the slot.</returns>
    public static bool Complete(Func<bool> trySetResult, Action forgetHolder, Action releaseSlot)
    {
        if (trySetResult()) return true;
        forgetHolder();
        releaseSlot();
        return false;
    }

    /// <summary>True only when this waiter is the one recorded as holding the slot.</summary>
    public static bool IsThisHolder(long? heldSequence, long waiterSequence) =>
        heldSequence is long s && s == waiterSequence;

    /// <summary>
    /// 1.15.6.428: true when <paramref name="key"/> is held by <paramref name="sequence"/>. A cancelled waiter of the same file
    /// (same key, earlier sequence) must not take this path: that would free the later download's slot and leave a sticky extra
    /// semaphore permit.
    /// </summary>
    public static bool ForgetIfHolder(IReadOnlyDictionary<string, long> holderSeq, string? key, long sequence)
    {
        if (string.IsNullOrEmpty(key)) return false;
        return holderSeq.TryGetValue(key, out var held) && held == sequence;
    }
}

/// <summary>Identifies one wait for a download slot (the file hash plus this waiter's sequence). The task completes when the slot is held.</summary>
public readonly record struct SlotTicket(string Key, long Sequence, Task Task);
