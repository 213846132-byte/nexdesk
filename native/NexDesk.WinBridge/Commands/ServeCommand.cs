using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using NexDesk.WinBridge.Cli;

namespace NexDesk.WinBridge.Commands
{
    /// <summary>
    /// Persistent JSON-lines host.
    ///
    /// The one-shot CLI pays a full .NET + WinForms start-up (roughly 80-120 ms) for
    /// every screenshot or input event, which dominates the remote-control latency.
    /// `serve` keeps a single STA process warm and answers one request per line:
    ///
    ///   {"id":"1","command":"screenshot","args":["--format","jpeg","--max-width","1280"]}
    ///
    /// Responses are `{"id":...,"ok":true,"result":{...}}` or
    /// `{"id":...,"ok":false,"error":"...","code":"..."}`.
    /// </summary>
    internal static class ServeCommand
    {
        /// <summary>Commands that own the console or block on user input must stay one-shot.</summary>
        private static readonly HashSet<string> Unserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "serve",
            "status-bar",
            "assist-dialog",
            "audio-loopback"
        };

        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly();

            // Reannounce UTF-8 on the inherited pipes; ConsoleSetup already configured
            // the encodings, but a host may attach late.
            ConsoleSetup.Configure();

            using var inputLease = StatefulInput.Start();
            string? line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                HandleLine(line);
            }
        }

        private static void HandleLine(string line)
        {
            string id = "0";
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    WriteError("0", "请求必须是 JSON 对象", "invalid_request");
                    return;
                }

                if (root.TryGetProperty("id", out JsonElement idElement))
                {
                    id = idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString() ?? "0"
                        : idElement.ToString();
                }

                string command = root.TryGetProperty("command", out JsonElement commandElement)
                    ? (commandElement.GetString() ?? string.Empty)
                    : string.Empty;

                if (string.IsNullOrWhiteSpace(command))
                {
                    WriteError(id, "缺少 command 字段", "invalid_request");
                    return;
                }

                if (command.Trim() == "input-state")
                {
                    var args = root.GetProperty("args");
                    if (args.GetArrayLength() != 4 || args[0].GetString() != "--owner" || args[2].GetString() != "--events")
                        throw new UsageException("Invalid input-state arguments.");
                    StatefulInput.Apply(args[1].GetString(), args[3].GetString());
                    WriteSuccess(id, JsonSerializer.Serialize(new { ok = true, capabilities = new { relativeMove = true, xButtons = true } }));
                    return;
                }

                if (Unserved.Contains(command.Trim()))
                {
                    WriteError(id, $"命令 {command} 不支持常驻模式，请使用单次进程调用", "not_supported");
                    return;
                }

                var arguments = new List<string>();
                if (root.TryGetProperty("args", out JsonElement argsElement) &&
                    argsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in argsElement.EnumerateArray())
                    {
                        arguments.Add(item.ValueKind == JsonValueKind.String
                            ? item.GetString() ?? string.Empty
                            : item.ToString());
                    }
                }

                var forwarded = new string[arguments.Count + 1];
                forwarded[0] = command;
                arguments.CopyTo(forwarded, 1);

                var buffer = new StringWriter();
                JsonOut.SetTarget(buffer);
                int exitCode;
                try
                {
                    exitCode = CommandRouter.Execute(forwarded);
                }
                finally
                {
                    JsonOut.SetTarget(null);
                }

                string output = buffer.ToString().Trim();
                if (exitCode == 0)
                {
                    WriteSuccess(id, output.Length == 0 ? "null" : output);
                    return;
                }

                string message = "命令执行失败";
                string code = "internal_error";
                if (output.Length > 0)
                {
                    try
                    {
                        using JsonDocument errorDocument = JsonDocument.Parse(output);
                        if (errorDocument.RootElement.TryGetProperty("error", out JsonElement errorElement))
                        {
                            message = errorElement.GetString() ?? message;
                        }

                        if (errorDocument.RootElement.TryGetProperty("code", out JsonElement codeElement))
                        {
                            code = codeElement.GetString() ?? code;
                        }
                    }
                    catch (JsonException)
                    {
                        message = output.Length > 500 ? output.Substring(0, 500) : output;
                    }
                }

                WriteError(id, message, code);
            }
            catch (JsonException exception)
            {
                WriteError(id, $"请求不是合法 JSON: {exception.Message}", "invalid_json");
            }
            catch (Exception exception)
            {
                ConsoleSetup.Log("serve error: " + exception);
                WriteError(id, exception.Message, "internal_error");
            }
        }

        private static void WriteSuccess(string id, string resultJson)
        {
            Write("{\"id\":" + JsonSerializer.Serialize(id) + ",\"ok\":true,\"result\":" + resultJson + "}");
        }

        private static void WriteError(string id, string message, string code)
        {
            Write(
                "{\"id\":" + JsonSerializer.Serialize(id) +
                ",\"ok\":false,\"error\":" + JsonSerializer.Serialize(message) +
                ",\"code\":" + JsonSerializer.Serialize(code) + "}");
        }

        private static void Write(string payload)
        {
            Console.Out.Write(payload);
            Console.Out.Write('\n');
            Console.Out.Flush();
        }
    }
}
