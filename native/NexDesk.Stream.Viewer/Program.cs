using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// CLI entry point for the native viewer:
/// <c>NexDesk.Stream.Viewer --host &lt;ip&gt; --port &lt;udpPort&gt; --session-id &lt;uint&gt;
/// --session-key &lt;hex64&gt; [--title &lt;text&gt;] [--fps &lt;fps&gt;] [--bitrate-kbps &lt;kbps&gt;]
/// [--codec &lt;h264|hevc&gt;] [--fullscreen]</c>. The session key is never echoed in logs or errors.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        TryAttachParentConsole();

        if (!ViewerCliOptions.TryParse(args, out ViewerCliOptions? options, out string? error, out bool helpRequested))
        {
            Console.Error.WriteLine("error: " + error);
            ViewerCliOptions.WriteUsage(Console.Error);
            return 2;
        }
        if (helpRequested)
        {
            ViewerCliOptions.WriteUsage(Console.Out);
            return 0;
        }

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        }
        catch
        {
            // Older runtimes: the runtimeconfig ApplicationHighDpiMode setting still applies.
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // Safe summary only: session key material is never printed.
        Console.WriteLine("NexDesk.Stream.Viewer " + options!.ToRedactedString());
        using var window = new NativeViewerWindow(options);
        Application.Run(window);
        return window.ExitCode;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    /// <summary>WinExe has no console by default; attach to the parent console so --help/errors are visible.</summary>
    private static void TryAttachParentConsole()
    {
        try
        {
            if (AttachConsole(-1))
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(stdout);
                var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                Console.SetError(stderr);
            }
        }
        catch
        {
            // No parent console or stdout is redirected: keep whatever handles exist.
        }
    }
}
