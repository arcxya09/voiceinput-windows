using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RealtimeTranscription.Desktop.Input;

// Read the mandatory integrity label with query-only handles. Windows remains
// the authority for every input operation, including after these checks.
internal static class InputIntegrity
{
    private static readonly Lazy<int?> OwnLevel = new(() => ReadLevel((uint)Environment.ProcessId));

    internal static string? Refusal(NativeTarget target)
    {
        var own = OwnLevel.Value;
        if (own == null) return "AccessUnknown";
        string? Check(uint process)
        {
            var level = ReadLevel(process);
            return level == null ? "AccessUnknown" : level.Value > own.Value ? "Restricted" : null;
        }
        var refusal = Check(target.Process);
        if (refusal != null) return refusal;
        if (Win32.GetWindowThreadProcessId(target.Focus, out uint childProcess) == 0) return "AccessUnknown";
        return childProcess == target.Process ? null : Check(childProcess);
    }

    private static int? ReadLevel(uint processId)
    {
        const uint queryLimitedInformation = 0x1000, tokenQuery = 0x0008;
        const int tokenIntegrityLevel = 25;
        using var process = OpenProcess(queryLimitedInformation, false, processId);
        if (process.IsInvalid || !OpenProcessToken(process, tokenQuery, out var token)) return null;
        using (token)
        {
            GetTokenInformation(token, tokenIntegrityLevel, IntPtr.Zero, 0, out uint size);
            if (size == 0 || size > 1024) return null;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetTokenInformation(token, tokenIntegrityLevel, buffer, size, out _)) return null;
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, IntPtr information, uint length, out uint needed);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
