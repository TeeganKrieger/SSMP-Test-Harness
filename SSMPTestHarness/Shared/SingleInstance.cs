using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Game 1.1.33502 runs only one copy: the Unity player holds a named mutex ("...SingleInstanceMutex-Default") while it runs. Several copies on one PC are
/// the test setup, so the harness closes that one handle in its OWN process. Never another process, never another handle type. Windows, 64 bit.
/// </summary>
public static class SingleInstance {
    public const string Marker = "SingleInstanceMutex";

    public sealed class Result {
        public bool Found, Closed;
        public string? Name, Error;
        /// <summary>Every named mutant of this process: the true name shows here if <see cref="Marker"/> is the wrong guess.</summary>
        public List<string> Mutants = new();
    }

    private const int ProcessHandleInformation = 51, ObjectNameInformation = 1, ObjectTypeInformation = 2;
    private const int StatusInfoLengthMismatch = unchecked((int) 0xC0000004);
    /// <summary>PROCESS_HANDLE_SNAPSHOT_INFORMATION on 64 bit: two pointers of header, then entries that begin with the handle value.</summary>
    private const int HeaderSize = 16, EntrySize = 40;

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr buffer, int length, out int needed);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryObject(IntPtr handle, int infoClass, IntPtr buffer, int length, out int needed);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>The handle values of a snapshot buffer; never reads past <paramref name="length"/>.</summary>
    public static List<IntPtr> Handles(IntPtr buffer, int length) {
        var list = new List<IntPtr>();
        if (length < HeaderSize) return list;
        var count = Math.Min(Marshal.ReadInt64(buffer), (length - HeaderSize) / EntrySize);
        for (var i = 0; i < count; i++) list.Add(new IntPtr(Marshal.ReadInt64(buffer, HeaderSize + i * EntrySize)));
        return list;
    }

    /// <summary>The text of the UNICODE_STRING at the start of a buffer (64 bit: length in bytes, pointer at offset 8).</summary>
    public static string Text(IntPtr buffer) {
        var bytes = (ushort) Marshal.ReadInt16(buffer);
        var chars = Marshal.ReadIntPtr(buffer, 8);
        return bytes == 0 || chars == IntPtr.Zero ? "" : Marshal.PtrToStringUni(chars, bytes / 2);
    }

    public static Result Close() {
        var result = new Result();
        var snapshot = IntPtr.Zero;
        var info = IntPtr.Zero;
        try {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8) {
                result.Error = "not 64 bit Windows";
                return result;
            }

            var size = 1 << 16;
            int status, needed;
            while (true) {
                snapshot = Marshal.AllocHGlobal(size);
                status = NtQueryInformationProcess(GetCurrentProcess(), ProcessHandleInformation, snapshot, size, out needed);
                if (status != StatusInfoLengthMismatch || size >= 1 << 24) break;
                Marshal.FreeHGlobal(snapshot);
                snapshot = IntPtr.Zero;
                size = Math.Max(size * 2, needed + 4096);
            }

            if (status < 0) {
                result.Error = $"NtQueryInformationProcess: 0x{status:X8}";
                return result;
            }

            const int infoSize = 1 << 16;
            info = Marshal.AllocHGlobal(infoSize);
            foreach (var handle in Handles(snapshot, size)) {
                // the type first: asking a pipe or a file for its name can hang
                if (NtQueryObject(handle, ObjectTypeInformation, info, infoSize, out _) < 0 || Text(info) != "Mutant") continue;
                if (NtQueryObject(handle, ObjectNameInformation, info, infoSize, out _) < 0) continue;
                var name = Text(info);
                if (name.Length == 0) continue;
                result.Mutants.Add(name);
                if (name.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) < 0) continue;
                (result.Found, result.Name) = (true, name);
                result.Closed = CloseHandle(handle);
                if (!result.Closed) result.Error = $"CloseHandle: error {Marshal.GetLastWin32Error()}";
            }
        } catch (Exception e) {
            result.Error = e.GetType().Name + ": " + e.Message;
        } finally {
            if (snapshot != IntPtr.Zero) Marshal.FreeHGlobal(snapshot);
            if (info != IntPtr.Zero) Marshal.FreeHGlobal(info);
        }

        return result;
    }
}
