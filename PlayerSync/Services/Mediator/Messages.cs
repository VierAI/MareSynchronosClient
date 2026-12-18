using Dalamud.Game.ClientState.Objects.Types;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Dto;
using MareSynchronos.API.Dto.CharaData;
using MareSynchronos.API.Dto.Emote;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.API.Dto.Stage;
using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Models;
using MareSynchronos.WebAPI.Files.Models;
using System.Collections.Concurrent;
using System.Numerics;

namespace MareSynchronos.Services.Mediator;

#pragma warning disable MA0048 // File name must match type name
#pragma warning disable S2094
public record SwitchToIntroUiMessage : MessageBase;
public record SwitchToMainUiMessage : MessageBase;
public record OpenSettingsUiMessage : MessageBase;
public record OpenPlayerAnalysisViewerUIUiMessage : MessageBase;
public record DalamudLoginMessage : MessageBase;
public record DalamudLogoutMessage : MessageBase;
public record PriorityFrameworkUpdateMessage : SameThreadMessage;
public record FrameworkUpdateMessage : SameThreadMessage;
public record ClassJobChangedMessage(GameObjectHandler GameObjectHandler) : MessageBase;
public record DelayedFrameworkUpdateMessage : SameThreadMessage;
public record ZoneSwitchStartMessage : MessageBase;
public record ZoneSwitchEndMessage : MessageBase;
public record CutsceneStartMessage : MessageBase;
public record PauseSyncMessage : MessageBase;
public record GposeStartMessage : SameThreadMessage;
public record GposeEndMessage : MessageBase;
public record CutsceneEndMessage : MessageBase;
public record ResumeSyncMessage : MessageBase;
public record ChangeFilterMessage : MessageBase;
public record UnpauseByReasonMessage(PauseReason Reason) : MessageBase;
public record CutsceneFrameworkUpdateMessage : SameThreadMessage;
public record ConnectedMessage(ConnectionDto Connection) : MessageBase;
public record DisconnectedMessage : SameThreadMessage;
public record PairOfflineMessage(Pair Pair) : MessageBase;
public record PenumbraModSettingChangedMessage : MessageBase;
public record PenumbraInitializedMessage : MessageBase;
public record PenumbraDisposedMessage : MessageBase;
public record PenumbraRedrawMessage(IntPtr Address, int ObjTblIdx, bool WasRequested) : SameThreadMessage;
public record GlamourerChangedMessage(ObjectKind? ObjectKind) : MessageBase;
public record PlayerDrawEndMessage(string PlayerName) : MessageBase;
public record HeelsOffsetMessage : MessageBase;
public record PenumbraResourceLoadMessage(IntPtr GameObject, string GamePath, string FilePath) : SameThreadMessage;
public record PenumbraSoundResourceLoadMessage(ulong ContentId, string FilePath, string GamePath = "", bool Raw = false) : SameThreadMessage; // 1704: Raw = not redirected
public record CustomizePlusMessage(ObjectKind? ObjectKind, bool All = false) : MessageBase;
public record HonorificMessage(string NewHonorificTitle) : MessageBase;
public record MoodlesMessage(ObjectKind? ObjectKind) : MessageBase;
public record MoodlesRemoteMessage(IntPtr Address, string Data) : MessageBase;
public record LociReadyMessage : MessageBase;
public record LociDisposedMessage : MessageBase;
public record LociUpdateMessage(ObjectKind? ObjectKind) : MessageBase;
public record PetNamesReadyMessage : MessageBase;
public record PetNamesMessage(string PetNicknamesData) : MessageBase;
public record HonorificReadyMessage : MessageBase;
public record TransientResourceChangedMessage(ObjectKind? ObjectKind) : MessageBase;
public record HaltScanMessage(string Source) : MessageBase;
public record ResumeScanMessage(string Source) : MessageBase;
public record NotificationMessage
    (string Title, string Message, NotificationType Type, TimeSpan? TimeShownOnScreen = null, string? UpdatedStageFilename = null, string? UpdatedStageId = null, Pair? Pair = null, string? PlayerLinkName = null, string? PlayerIdent = null) : MessageBase; // 1414: Pair = player link in chat; 1417: name/ident for players who are not pairs
// 1.15.6.426: Caller names who asked (logged at INF for forced ones); Light = no mods/redraw when unchanged; CapRefresh = capped files only.
public record ReapplyCachedPairDataMessage(Pair Pair, bool Force = true, string Caller = "", bool Light = false, bool CapRefresh = false) : MessageBase;
// 1.15.6.426: which parts changed (gear never redraws; body only in "Gear and bodies"); FromSettings = a settings change (no redraw).
public record TextureCapReadyMessage(string Uid, bool GearChanged = true, bool BodyChanged = false, bool FromSettings = false) : MessageBase;
public record PSyncRestoreKeptPairDataMessage(Pair Pair) : MessageBase; // 1.15.6.219: re-apply after a reconnect (1.15.6.220: data taken from the stash by the handler)
public record OpenSettingsGameUiMessage : MessageBase;
public record CreateCacheForObjectMessage(GameObjectHandler ObjectToCreateFor) : SameThreadMessage;
public record CreateCacheForEverythingMessage() : MessageBase;
public record ClearCacheForObjectMessage(GameObjectHandler ObjectToCreateFor) : SameThreadMessage;
public record CharacterDataCreatedMessage(CharacterData CharacterData) : SameThreadMessage;
public record AddonPluginChangesCreatedMessage(PlayerChanges PlayerChanges, string Data) : MessageBase; // not making this same thread for now
public record CharacterDataAnalyzedMessage : MessageBase;
public record PenumbraStartRedrawMessage(string Name) : MessageBase;
public record PenumbraEndRedrawMessage(string Name) : MessageBase;
public record FrameworkCharactersChangedMessage(IReadOnlyList<FrameworkCharacterChange> Changes) : SameThreadMessage;
public record HubReconnectingMessage(Exception? Exception) : SameThreadMessage;
public record HubReconnectedMessage(string? Arg) : SameThreadMessage;
public record HubClosedMessage(Exception? Exception) : SameThreadMessage;
public record DownloadBatchInfo(string DisplayName, string DisplayType, GameObjectHandler? GameObject, Pair? Pair = null)
{
    // 1.15.6.428: unique per constructed batch so two concurrent downloads for the same pair do not collide in the ledger or overlay.
    public long BatchId { get; } = Interlocked.Increment(ref NextBatchId);
    private static long NextBatchId;
}

public record DownloadStartedMessage(DownloadBatchInfo BatchInfo, ConcurrentDictionary<string, FileDownloadStatus> DownloadStatus) : MessageBase;
public record DownloadFinishedMessage(DownloadBatchInfo BatchInfo) : MessageBase;
public record UiToggleMessage(Type UiType) : MessageBase;
public record UiOpenMessage(Type UiType) : SameThreadMessage;
public record CloseWindowMessage : MessageBase;
public record ToggleCollapseMessage : MessageBase;
public record PrefillJoinSyncshellParameters(string GroupId, bool ExpectPasswordless, bool IsGuestModeEnabled) : MessageBase;
public record PreloadJoinSyncshellDtoMessage(GroupJoinInfoDto Dto, string Password) : MessageBase;
public record PlayerUploadingMessage(GameObjectHandler Handler, bool IsUploading) : MessageBase;
public record ClearProfileDataMessage(UserData? UserData = null, bool UpdateProfileStatus = false) : MessageBase;
public record CyclePauseMessage(UserData UserData) : MessageBase;
public record PauseMessage(UserData UserData, PauseReason Reason, PauseDuration? PauseDuration, bool SetSticky = false, UserPermissions? Permissions = null, Action? OnPaused = null) : MessageBase;
public record UnPauseMessage(UserData UserData, bool Notification) : MessageBase;
public record ProfilePopoutToggle(Pair? Pair) : MessageBase;
public record CompactUiChange(Vector2 Size, Vector2 Position) : MessageBase;
public record ProfileOpenStandaloneMessage(Pair Pair) : MessageBase;
public record RemoveWindowMessage(WindowMediatorSubscriberBase Window) : MessageBase;
public record RefreshUiMessage : MessageBase;
public record OpenBanUserPopupMessage(Pair PairToBan, GroupFullInfoDto GroupFullInfoDto) : MessageBase;
public record OpenBlockUserPopupMessage(UserData User, Action<Task<bool>>? OnBlockStarted = null) : MessageBase;
public record OpenPauseUserPopupMessage(PauseMessage Request) : MessageBase;
public record OpenChangelogPopupMessage(string Version, string ChangelogText) : MessageBase;
public record ForceShowChangelogMessage() : MessageBase;
public record OpenSyncshellAdminPanel(GroupFullInfoDto GroupInfo) : MessageBase;
public record OpenSyncshellProfilePanel(GroupFullInfoDto GroupInfo) : MessageBase;
public record OpenPermissionWindow(Pair Pair) : MessageBase;
public record OpenStageDetailsWindow(StageFullInfoDto? StartingStageInfo, string? OwningGroupId) : MessageBase;
public record OpenStageUpdateWindow(string StageId, string NewDefinitionFilename) : MessageBase;
public record DownloadLimitChangedMessage() : SameThreadMessage;
// Priority list, tiers or the in-game friends set changed: re-tier waiting and running downloads.
public record PriorityChangedMessage() : MessageBase;
public record TargetPairMessage(Pair? Pair, TargetType TargetType) : MessageBase;
public record CombatOrPerformanceStartMessage : MessageBase;
public record CombatOrPerformanceEndMessage : MessageBase;
public record PlayerIdleStartMessage : MessageBase;
public record PlayerIdleEndMessage : MessageBase;
public record EventMessage(Event Event) : MessageBase;
public record DataApplicationEventMessage(DataApplicationEvent Event) : MessageBase;
public record PenumbraDirectoryChangedMessage(string? ModDirectory) : MessageBase;
public record PenumbraRedrawCharacterMessage(ICharacter Character) : SameThreadMessage;
public record GameObjectHandlerCreatedMessage(GameObjectHandler GameObjectHandler, bool OwnedObject) : SameThreadMessage;
public record GameObjectHandlerDestroyedMessage(GameObjectHandler GameObjectHandler, bool OwnedObject) : SameThreadMessage;
public record HaltCharaDataCreation(bool Resume = false) : SameThreadMessage;
public record GposeLobbyUserJoin(UserData UserData) : MessageBase;
public record GPoseLobbyUserLeave(UserData UserData) : MessageBase;
public record GPoseLobbyReceiveCharaData(CharaDataDownloadDto CharaDataDownloadDto) : MessageBase;
public record GPoseLobbyReceivePoseData(UserData UserData, PoseData PoseData) : MessageBase;
public record GPoseLobbyReceiveWorldData(UserData UserData, WorldData WorldData) : MessageBase;
public record OpenCharaDataHubWithFilterMessage(UserData UserData) : MessageBase;
public record BroadcastListeningChanged(bool isListening) : MessageBase;
public record GroupMembershipChanged(GroupPairUserInfoDto Dto) : MessageBase;
public record GroupInfoChanged(GroupInfoDto GroupInfo) : MessageBase;
public record GroupZoneSetEnableState(bool isEnabled = false) : MessageBase;
public record GroupZoneSyncUpdateMessage : MessageBase;
public record ToggleThemeEditorMessage : MessageBase;
public record RedrawNameplateMessage : MessageBase;
public record PairRequestsUpdateMessage(UserPairRequestsDto Dto) : MessageBase;
public record UpdateGroupInvitesMessage(GroupJoinInvitesDto Dto) : MessageBase;
public record EmoteSyncUpdateMessage(EmoteResponseDto Dto) : MessageBase;
public record EmoteSyncStartMessage(ScheduledEmoteActionDto Dto) : MessageBase;
public record JsonDataTypeMessage(JsonDataTypeDto Dto) : MessageBase;
public record StageSettingsChangedMessage() : MessageBase;
public record StageSubscriptionsChangedMessage(StageFullInfoDto[] AddedSubscribedStages, string[] RemovedSubscribedStageIds) : MessageBase;
public record StageSubscribedContentsChangedMessage(string StageId, StageContentsDto NewContents) : MessageBase;
public record StageSubscribedStateChangedMessage(string StageId, StageStateDto NewState) : MessageBase;
public record StageCustomizeChangedMessage(string StageId, StageCustomizeDto NewCustomize) : MessageBase;
public record ShowStageWithIdMessage(string StageId) : MessageBase;
public record ShowStagesForUserMessage(string UidOrAlias) : MessageBase;
public record ShowStagesForGroupMessage(string GidOrAlias) : MessageBase;
public record StageDeletedMessage(string StageId) : MessageBase;
public record StageCreatedMessage(StageFullInfoDto Stage) : MessageBase;
#pragma warning restore S2094
#pragma warning restore MA0048 // File name must match type name
