using System;
using System.Text;

namespace NexDesk.WinBridge.Cli
{
    internal static class ConsoleSetup
    {
        /// <summary>
        /// Use UTF-8 for both pipes. This keeps Chinese activity text and clipboard contents
        /// intact when the process is driven by Node/Python over stdin/stdout.
        /// </summary>
        public static void Configure()
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch
            {
                // Best effort: a closed or exotic stdio handle must not stop the bridge.
            }

            try
            {
                Console.InputEncoding = new UTF8Encoding(false);
            }
            catch
            {
                // Best effort.
            }
        }

        /// <summary>Diagnostics must never pollute the single-line JSON stdout protocol.</summary>
        public static void Log(string message)
        {
            try
            {
                Console.Error.WriteLine(message);
                Console.Error.Flush();
            }
            catch
            {
                // Ignore a closed stderr pipe.
            }
        }
    }
}
