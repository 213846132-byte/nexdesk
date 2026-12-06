using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexDesk.WinBridge.Cli
{
    /// <summary>
    /// The only writer allowed on stdout. One compact JSON document per line, always flushed.
    /// Logs and diagnostics go through <see cref="ConsoleSetup.Log"/> (stderr).
    /// </summary>
    internal static class JsonOut
    {
        private static readonly object Gate = new object();

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };

        public static void Write(object payload)
        {
            string json = JsonSerializer.Serialize(payload, payload.GetType(), Options);

            lock (Gate)
            {
                Console.Out.Write(json);
                Console.Out.Write('\n');
                Console.Out.Flush();
            }
        }

        public static void WriteError(string message, string code)
        {
            Write(new ErrorPayload(message, code));
        }

        public static void TryWriteError(string message, string code)
        {
            try
            {
                WriteError(message, code);
            }
            catch
            {
                // stdout is gone; the exit code still communicates the failure.
            }
        }

        private sealed class ErrorPayload
        {
            public ErrorPayload(string error, string code)
            {
                Error = error;
                Code = code;
            }

            public string Error { get; }

            public string Code { get; }
        }
    }
}
