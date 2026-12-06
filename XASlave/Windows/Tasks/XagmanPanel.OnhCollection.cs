using System;
using System.Globalization;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using XASlave.Data;
using XASlave.Services;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private bool onhCollectionTransferActive;
    private bool onhCollectionCancellationObserved;
    private bool onhCollectionLocalCleanup;
    private bool onhCollectionTradeAdmitted;
    private bool onhCollectionHeld;
    private bool onhCollectionObserverSubscribed;
    private object? onhAdmissionProvider;
    private bool onhIncomingRefusalPending;
    private DateTime onhIncomingRefusalSince;
    private uint onhCollectionEntityId;
    private long onhCollectionTaskRunId;
    private string onhCollectionSession = string.Empty;
    private string onhCollectionCharacter = string.Empty;
    private string onhCollectionPartner = string.Empty;
    private string onhTradeCancelledMessage = string.Empty;
    private string onhTradeCompletedMessage = string.Empty;
    private DateTime onhCollectionAdmittedAt;
    private bool IsXagmanOnhCollectionTransfer => xagmanRunning
        && plugin.Configuration.XagmanOutsideNetworkHelper
        && xagmanActiveRole == XagmanRole.FranchiseOwner
        && xagmanOnhPhase == XagmanOnhPhase.FoGiving
        && onhCollectionTransferActive && !onhCollectionHeld;

    private bool TryStartXagmanOnhCollectionObservation()
    {
        StopXagmanOnhCollectionObservation();
        try
        {
            // LogMessage 36/38 are the game's cancellation/completion chat records (base kind 57).
            // Default sheet language is the current game client language, not the plugin UI language.
            var sheet = Plugin.DataManager.GetExcelSheet<LogMessage>();
            if (!sheet.TryGetRow(36, out var cancelled) || !sheet.TryGetRow(38, out var completed)) return false;
            onhTradeCancelledMessage = cancelled.Text.ExtractText().Trim();
            onhTradeCompletedMessage = completed.Text.ExtractText().Trim();
            if (onhTradeCancelledMessage.Length == 0 || onhTradeCompletedMessage.Length == 0
                || onhTradeCancelledMessage == onhTradeCompletedMessage) return false;
            if (!plugin.DropboxQueue.TryCaptureXagmanProviderIdentity(out var provider, out _)) return false;
            onhAdmissionProvider = provider;
            plugin.MessageLog.MessageObserved += ObserveXagmanOnhCollectionMessage;
            onhCollectionObserverSubscribed = true;
            return true;
        }
        catch (Exception error)
        {
            Plugin.Log.Warning(error, "[Xagman ONH] Could not resolve localized trade message identities.");
            return false;
        }
    }

    private void StopXagmanOnhCollectionObservation()
    {
        if (onhCollectionObserverSubscribed)
            plugin.MessageLog.MessageObserved -= ObserveXagmanOnhCollectionMessage;
        onhCollectionObserverSubscribed = false;
        // A failed safety shutdown can be retried after the run itself is reset.
        // Keep its provider pin so that retry cannot silently take over a replacement.
        if (!xagmanTradeSafetySessionActive) onhAdmissionProvider = null;
        onhIncomingRefusalPending = false;
    }

    private void ResetXagmanOnhCollection()
    {
        onhCollectionTransferActive = onhCollectionCancellationObserved = false;
        onhCollectionLocalCleanup = onhCollectionTradeAdmitted = false;
        onhCollectionSession = onhCollectionCharacter = onhCollectionPartner = string.Empty;
        onhCollectionEntityId = 0;
    }

    private void MarkXagmanOnhLocalTradeCleanup()
    {
        if (plugin.Configuration.XagmanOutsideNetworkHelper)
        {
            // Never erase a cancellation already observed before our cleanup started.
            onhCollectionLocalCleanup = true;
            onhCollectionTradeAdmitted = false;
        }
    }

    private bool CanMutateXagmanOnhProvider(out string failure)
    {
        failure = string.Empty;
        // The pin is captured before ONH admission is installed. Startup before that point
        // and connected mode keep their existing behavior; a pinned replacement is never owned.
        return onhAdmissionProvider == null
            || plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(onhAdmissionProvider, out failure);
    }

    private void ObserveXagmanOnhCollectionTradeStart(uint entityId)
    {
        if (!IsXagmanOnhCollectionTransfer
            || onhCollectionCancellationObserved
            || onhCollectionLocalCleanup || !plugin.TaskRunner.IsRunning) return;
        var actor = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
        if (actor == null || actor.EntityId != entityId) return;
        onhCollectionTradeAdmitted = true;
        onhCollectionEntityId = entityId;
        onhCollectionTaskRunId = plugin.TaskRunner.CurrentRunId;
        onhCollectionSession = onhSession;
        onhCollectionCharacter = xagmanActiveCharacter;
        onhCollectionPartner = xagmanOnhEngagedPartner;
        onhCollectionAdmittedAt = DateTime.UtcNow;
    }

    private void ObserveXagmanOnhCollectionMessage(MessageLogEntry entry)
    {
        if (Plugin.Framework.IsInFrameworkUpdateThread && xagmanOnhPhase == XagmanOnhPhase.TonyReceiving
            && !onhCollectionLocalCleanup && !onhIncomingRefusalPending && ((int)entry.ChatType & 0x7f) == 57
            && entry.CapturedUtc >= onhTradeStarted)
        {
            if (entry.Message.Equals(onhTradeCancelledMessage, StringComparison.Ordinal)) onhReceiverCancelled = true;
            if (entry.Message.Equals(onhTradeCompletedMessage, StringComparison.Ordinal))
            {
                onhReceiverTraded = true;
                onhLastActivity = DateTime.UtcNow;
            }
        }
        // Consume only fresh delivered events, never the retained chat snapshot or visible _TextError.
        if (!Plugin.Framework.IsInFrameworkUpdateThread || !IsXagmanOnhCollectionTransfer
            || !onhCollectionTradeAdmitted || onhCollectionLocalCleanup
            || ((int)entry.ChatType & 0x7f) != 57 || entry.CapturedUtc < onhCollectionAdmittedAt
            || !plugin.TaskRunner.IsRunning || plugin.TaskRunner.CurrentRunId != onhCollectionTaskRunId
            || onhSession != onhCollectionSession
            || !xagmanActiveCharacter.Equals(onhCollectionCharacter, StringComparison.OrdinalIgnoreCase)
            || !xagmanOnhEngagedPartner.Equals(onhCollectionPartner, StringComparison.OrdinalIgnoreCase)) return;
        var actor = FindXagmanOnhPlayer(onhCollectionPartner);
        if (actor == null || actor.EntityId != onhCollectionEntityId) return;
        if (entry.Message.Equals(onhTradeCompletedMessage, StringComparison.Ordinal))
        {
            onhCollectionTradeAdmitted = false;
            return;
        }
        if (!entry.Message.Equals(onhTradeCancelledMessage, StringComparison.Ordinal)) return;
        onhCollectionCancellationObserved = true;
        onhCollectionTradeAdmitted = false;
        // Stop queued dispatch in this event, before the next TaskRunner poll. Preserve the
        // bounded batch so that its normal quiet settlement can reconcile actual inventory.
        if (!TryStopXagmanDropboxTradeQueue(preserveCapacityBatch: true)
            || !TrySetXagmanDropboxAutoAccept(false))
        {
            HoldXagmanOnhCollection("Could not stop the admitted collection after cancellation.");
            return;
        }
        plugin.TaskRunner.AddLog($"Xagman ONH: collection cancellation observed for {onhCollectionPartner}; settling before retirement.");
    }

    private void HoldXagmanOnhCollection(string detail)
    {
        // Keep the active run's goals and retirement set. The operator's explicit Stop still resets them.
        onhCollectionHeld = true;
        MarkXagmanOnhLocalTradeCleanup();
        if (onhAdmissionProvider != null && plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(onhAdmissionProvider, out _))
        {
            TryStopXagmanDropboxTradeQueue();
            TrySetXagmanDropboxAutoAccept(false);
            if (OnhTradeOpen) TryAbortXagmanTradeWindow();
        }
        else CancelXagmanTradeBatch(); // Never mutate a replacement provider.
        plugin.TaskRunner.AddLog("Xagman ONH: collection held: " + detail);
        xagmanStatus = XagmanStatus.Paused;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            global::XASlave.Localization.UiMessage.Authored("ONH collection is paused because trade cleanup could not be confirmed. Stop the run after reviewing the task log."));
        plugin.TaskRunner.RequestHalt(detail);
    }

    private bool SuppressXagmanOnhIncomingTrade()
    {
        // Called before the native incoming status update. Both Dropbox's lock and yes/no
        // confirmation paths require Active or a busy task manager; suppress and read back both.
        onhIncomingRefusalPending = true;
        onhIncomingRefusalSince = DateTime.UtcNow;
        MarkXagmanOnhLocalTradeCleanup();
        if (onhAdmissionProvider == null || !plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(onhAdmissionProvider, out _)
            || !TryStopXagmanDropboxTradeQueue(preserveCapacityBatch: true)
            || !TrySetXagmanDropboxAutoAccept(false)
            || !plugin.DropboxQueue.TryConfirmXagmanAcceptanceSuppressed(onhAdmissionProvider, out _))
        {
            HoldXagmanOnhCollection("Could not suppress provider confirmation for a refused incoming trade.");
            return false;
        }
        if (onhCollectionTransferActive || xagmanTradeBatch != null)
            HoldXagmanOnhCollection("An unrelated incoming trade interrupted an active transfer; goals are retained for review.");
        return true;
    }

    private bool UpdateXagmanOnhIncomingRefusal()
    {
        if (!onhIncomingRefusalPending) return true;
        if (onhCollectionHeld) return false;
        if (OnhTradeOpen || Plugin.Condition[ConditionFlag.TradeOpen]
            || !plugin.IpcClient.DropboxTryGetBusy(out var busy) || busy)
        {
            if ((DateTime.UtcNow - onhIncomingRefusalSince).TotalSeconds > 15)
                HoldXagmanOnhCollection("A refused incoming trade did not settle.");
            return false;
        }
        if (onhAdmissionProvider == null || !plugin.DropboxQueue.TryConfirmXagmanAcceptanceSuppressed(onhAdmissionProvider, out _))
        { HoldXagmanOnhCollection("The refused trade's provider state could not be confirmed."); return false; }
        onhIncomingRefusalPending = false;
        if (xagmanActiveRole == XagmanRole.Tony && xagmanOnhPhase is XagmanOnhPhase.TonySearch or XagmanOnhPhase.TonyReceiving)
            return TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Authored("ONH receiver ready"));
        return true;
    }
}
