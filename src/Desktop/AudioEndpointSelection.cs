using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace RealtimeTranscription.Desktop;

internal sealed class AudioEndpointUnavailableException()
    : InvalidOperationException("麦克风设备已断开或禁用，请连接设备或选择可用麦克风。") { }

internal sealed class AudioEndpointChoiceRequiredException(Exception cause)
    : InvalidOperationException("Windows 没有可用的默认麦克风。请在“设置 → 输入与麦克风”中选择要使用的设备并保存。", cause) { }

internal enum AudioEndpointSource { Selected, Communications, Console, Multimedia, OnlyActive }

internal static class AudioEndpointSelection
{
    private static readonly AudioEndpointSource[] DefaultRoles =
        [AudioEndpointSource.Communications, AudioEndpointSource.Console, AudioEndpointSource.Multimedia];

    internal static bool AffectsRecording(string? activeId, AudioEndpointSource source, string? changedId, AudioEndpointSource? defaultRole)
    {
        bool sameEndpoint = activeId != null && string.Equals(activeId, changedId, StringComparison.OrdinalIgnoreCase);
        if (defaultRole == null) return sameEndpoint; // Device removed or disabled.
        if (sameEndpoint || source == AudioEndpointSource.Selected) return false;
        // The enum follows selection priority. An unassigned higher role has no device to switch to.
        return defaultRole == source || (!string.IsNullOrEmpty(changedId) && defaultRole.Value < source);
    }

    internal static T Open<T>(string selectedId, Func<string, T> open, Func<AudioEndpointSource, string> getDefaultId,
        Func<IReadOnlyList<string>> getActiveIds, out AudioEndpointSource source)
    {
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Exception? lastUnavailable = null;

        bool TryOpen(string id, out T endpoint)
        {
            if (attempted.Add(id))
            {
                try { endpoint = open(id); return true; }
                catch (Exception error) when (IsUnavailable(error)) { lastUnavailable = error; }
            }
            endpoint = default!;
            return false;
        }

        source = AudioEndpointSource.Selected;
        if (!string.IsNullOrEmpty(selectedId) && TryOpen(selectedId, out var selected)) return selected;
        foreach (var role in DefaultRoles)
        {
            string id;
            try { id = getDefaultId(role); }
            catch (Exception error) when (IsUnavailable(error))
            {
                lastUnavailable = error;
                continue;
            }

            source = role;
            if (TryOpen(id, out var endpoint)) return endpoint;
        }

        // With no working default, only a single active capture device is unambiguous.
        var active = getActiveIds();
        if (active.Count > 1) throw new AudioEndpointChoiceRequiredException(lastUnavailable!);
        source = AudioEndpointSource.OnlyActive;
        if (active.Count == 1 && TryOpen(active[0], out var sole)) return sole;

        ExceptionDispatchInfo.Throw(lastUnavailable!);
        throw new UnreachableException();
    }

    private static bool IsUnavailable(Exception error) =>
        error is AudioEndpointUnavailableException ||
        error is COMException && error.HResult is
            unchecked((int)0x80070490) or // HRESULT_FROM_WIN32(ERROR_NOT_FOUND)
            unchecked((int)0x88890004);  // AUDCLNT_E_DEVICE_INVALIDATED
}
