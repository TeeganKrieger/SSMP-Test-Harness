using System.Runtime.InteropServices;
using SSMPTestHarness.Shared;

namespace HarnessCli;

internal static class SingleInstanceSelfTest {
    public static int Run() {
        var failures = 0;
        void Check(bool ok, string what) {
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
            if (!ok) failures++;
        }

        var buffer = Marshal.AllocHGlobal(256);
        var text = Marshal.StringToHGlobalUni("Mutant");
        try {
            Marshal.WriteInt64(buffer, 0, 2);
            Marshal.WriteInt64(buffer, 16, 0x44);
            Marshal.WriteInt64(buffer, 56, 0x48);
            Check(SingleInstance.Handles(buffer, 96).SequenceEqual([0x44, 0x48]) && SingleInstance.Handles(buffer, 56).Count == 1 && SingleInstance.Handles(buffer, 8).Count == 0,
                "single instance: the handle list is read, never past the buffer");
            Marshal.WriteInt16(buffer, 0, 12);
            Marshal.WriteIntPtr(buffer, 8, text);
            var read = SingleInstance.Text(buffer);
            Marshal.WriteInt16(buffer, 0, 0);
            Check(read == "Mutant" && SingleInstance.Text(buffer) == "", "single instance: object names are read");
        } finally {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(text);
        }

        if (!OperatingSystem.IsWindows()) Check(SingleInstance.Close() is { Found: false, Closed: false, Error: not null }, "single instance: does nothing outside Windows");
        return failures;
    }
}
