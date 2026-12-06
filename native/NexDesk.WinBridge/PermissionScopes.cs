using System;
using System.Collections.Generic;
using System.Linq;
using NexDesk.WinBridge.Cli;

namespace NexDesk.WinBridge
{
    internal sealed class ScopeDefinition
    {
        public ScopeDefinition(string id, string title, string description)
        {
            Id = id;
            Title = title;
            Description = description;
        }

        public string Id { get; }

        public string Title { get; }

        public string Description { get; }
    }

    /// <summary>
    /// Single source of truth for the five permission scopes. Order is the canonical order
    /// used by both the consent dialog and the agent protocol.
    /// </summary>
    internal static class PermissionScopes
    {
        public const string ViewScreen = "view_screen";
        public const string InputControl = "input_control";
        public const string FileTransfer = "file_transfer";
        public const string ShellExec = "shell_exec";
        public const string AiAutomation = "ai_automation";

        public static readonly ScopeDefinition[] All =
        {
            new ScopeDefinition(ViewScreen, "查看屏幕", "view_screen · 查看显示器画面与窗口信息"),
            new ScopeDefinition(InputControl, "键鼠与剪贴板控制", "input_control · 远程移动、点击、输入与剪贴板读写"),
            new ScopeDefinition(FileTransfer, "文件传输", "file_transfer · 上传、下载与浏览文件"),
            new ScopeDefinition(ShellExec, "命令行执行", "shell_exec · 通过 PowerShell / CMD 执行命令"),
            new ScopeDefinition(AiAutomation, "AI 自动化协助", "ai_automation · 允许 AI 助手调用本机自动化能力")
        };

        /// <summary>
        /// Parse a comma/semicolon separated scope list. Unknown names are rejected rather
        /// than silently dropped: a typo must never look like a successful grant.
        /// </summary>
        public static string[] Parse(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Array.Empty<string>();
            }

            var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] tokens = raw.Split(
                new[] { ',', ';' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (string token in tokens)
            {
                string normalized = token.ToLowerInvariant();
                if (!All.Any(scope => string.Equals(scope.Id, normalized, StringComparison.Ordinal)))
                {
                    string valid = string.Join(", ", All.Select(scope => scope.Id));
                    throw new UsageException($"Unknown scope '{token}'. Valid scopes: {valid}.");
                }

                requested.Add(normalized);
            }

            // Preserve the canonical protocol order, not the caller's order.
            return All.Where(scope => requested.Contains(scope.Id))
                .Select(scope => scope.Id)
                .ToArray();
        }

        public static ScopeDefinition? Find(string id)
        {
            return All.FirstOrDefault(scope => string.Equals(scope.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }
}
