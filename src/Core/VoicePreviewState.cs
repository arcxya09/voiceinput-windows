namespace RealtimeTranscription.Core;

public record VoiceTurnCompletion(string TurnId, string Status, string Text)
{
    public string? DeliveryState { get; init; }
}
public record VoiceInputNotice(string Status, string? TurnId = null);
public record VoicePreviewFrame(string Status, string Text, bool Dismiss)
{
    public string? DeliveryState { get; init; }
}

/// <summary>Feedback events carry their originating turn across the UI dispatcher.</summary>
public interface IVoicePreviewEvents
{
    event Action<string>? TurnStarted;
    event Action<VoiceTurnCompletion>? TurnCompleted;
    event Action<VoiceInputNotice>? Notice;
}

/// <summary>Accepts feedback for one turn and seals it after its final result is shown.</summary>
public sealed class VoicePreviewState
{
    public string? TurnId { get; private set; }
    public bool IsCompleted { get; private set; }

    public bool Begin(string turnId)
    {
        if (string.IsNullOrEmpty(turnId) || TurnId == turnId) return false;
        TurnId = turnId;
        IsCompleted = false;
        return true;
    }

    public VoicePreviewFrame? Snapshot(TranscriptSnapshot snapshot, bool busy, bool enabled, bool dictationOnly)
    {
        if (!busy || IsCompleted || snapshot.Session is not { } session || session.Id != TurnId || TurnId == null
            || session.DeliveryState is not ("Pending" or "Copying" or "Sending")) return null;
        string partial = JoinPartials(snapshot.Segments);
        return new(UiPresentation.Phase(snapshot, busy, enabled, dictationOnly)+(session.DeliveryState=="Pending"&&session.DeliveryReason.Length>0?" · 完成后复制":""),
            partial.Length > 0 ? partial : TranscriptText.Render(snapshot), false);
    }

    private static string JoinPartials(IReadOnlyList<SegmentData> segments)
    {
        System.Text.StringBuilder? builder = null;
        string? single = null;
        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            if (s.AsrState != AsrState.Partial) continue;
            if (single == null && builder == null) single = s.PartialText;
            else
            {
                builder ??= new System.Text.StringBuilder(single!).Append(' ');
                if (single != null) single = null;
                else builder.Append(' ');
                builder.Append(s.PartialText);
            }
        }
        return builder?.ToString() ?? single ?? "";
    }

    public VoicePreviewFrame? Complete(VoiceTurnCompletion result)
    {
        if (TurnId != result.TurnId || IsCompleted) return null;
        IsCompleted = true;
        return new(result.Status, result.Text, true) { DeliveryState = result.DeliveryState };
    }

    // In-turn reminders must not dismiss a recording, overwrite its final result,
    // or restart its hide timer after a delayed dispatcher callback.
    public bool CanShowNotice(VoiceInputNotice notice)
        => notice.TurnId == null && (TurnId == null || IsCompleted);
}
