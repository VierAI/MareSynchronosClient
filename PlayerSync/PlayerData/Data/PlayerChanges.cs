namespace MareSynchronos.PlayerData.Pairs;

public enum PlayerChanges
{
    ModFiles = 1,
    ModManip = 2,
    Glamourer = 3,
    Customize = 4,
    Heels = 5,
    Honorific = 7,
    ForcedRedraw = 8,
    Moodles = 9,
    PetNames = 10,
    Loci = 11,
    // 1.15.6.407: .scd-only file change. Mods are applied without ForcedRedraw when a looping
    // emote can be restarted from the start; otherwise the apply promotes this to ForcedRedraw.
    SoundOnlyRefresh = 12,
}
