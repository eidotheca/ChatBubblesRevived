using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace ChatBubbles
{
    public unsafe partial class ChatBubbles
    {
        private string? _logSession;
        private string _logError = string.Empty;
        private string? _logDirectoryDraft;
        private string DefaultChatLogDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XIVLauncher", "pluginConfigs", "ChatBubblesRevived", "ChatLogs");

        private string ChatLogDirectory => string.IsNullOrWhiteSpace(_configuration.LogDirectory)
            ? DefaultChatLogDirectory : _configuration.LogDirectory;

        private static string LogChannelLabel(XivChatType kind)
        {
            if (kind == XivChatType.TellIncoming) return "Tell (incoming)";
            if (kind == XivChatType.TellOutgoing) return "Tell (outgoing)";
            if (kind == XivChatType.CrossParty) return "Cross-world Party";
            if (kind == XivChatType.FreeCompany) return "Free Company";
            if (kind == XivChatType.NoviceNetwork) return "Novice Network";
            if (kind == XivChatType.StandardEmote) return "Standard Emote";
            if (kind == XivChatType.CustomEmote) return "Custom Emote";
            if (kind == XivChatType.PvPTeam) return "PvP Team";
            var name = kind.ToString();
            if (name.StartsWith("CrossLinkShell", StringComparison.Ordinal)) return "Cross-world Linkshell " + name[14..];
            if (name.StartsWith("Ls", StringComparison.Ordinal)) return "Linkshell " + name[2..];
            return name;
        }

        private static string SavedLogChannelLabel(XivChatType kind)
        {
            if (kind == XivChatType.FreeCompany) return "FC";
            if (kind == XivChatType.NoviceNetwork) return "NN";
            if (kind == XivChatType.CustomEmote) return "Emote";
            var name = kind.ToString();
            if (name.StartsWith("CrossLinkShell", StringComparison.Ordinal)) return "CWLS" + name[14..];
            if (name.StartsWith("Ls", StringComparison.Ordinal)) return "LS" + name[2..];
            return LogChannelLabel(kind);
        }

        private static string CleanLogText(string value) => new string(value
            .Replace("\r", " ").Replace("\n", " ").Replace("\t", " ")
            .Replace('\uE040', '[').Replace('\uE041', ']')
            .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.PrivateUse)
            .ToArray()).Trim();

        private static string EscapeLogMarkdown(string value)
        {
            var result = new StringBuilder();
            foreach (char c in value)
            {
                if ("\\`*_{}[]<>()#+-.!|~&".Contains(c)) result.Append('\\');
                result.Append(c);
            }
            return result.ToString();
        }

        private void RecordChat(IHandleableChatMessage message, XivChatType kind, bool bubbleEligible)
        {
            if (!_configuration.LogChat || (_configuration.LogScope == 1) != bubbleEligible ||
                !(_configuration.LogChannels?.Contains(kind) ?? false)) return;
            try
            {
                string text = CleanLogText(message.Message.TextValue);
                if (text.Length == 0) return;
                string sender = CleanLogText(message.Sender.Payloads.OfType<PlayerPayload>().FirstOrDefault()?.PlayerName ?? message.Sender.TextValue);
                if (kind == XivChatType.TellOutgoing || kind == XivChatType.Echo)
                {
                    string self = Services.ObjectTable.LocalPlayer?.Name.TextValue ?? "You";
                    sender = kind == XivChatType.TellOutgoing && sender.Length > 0 ? self + " → " + sender : self;
                }
                if (kind == XivChatType.StandardEmote) sender = string.Empty; // Already a complete sentence.
                if (kind == XivChatType.CustomEmote && sender.Length > 0 && text.StartsWith(sender + " ", StringComparison.Ordinal)) sender = string.Empty;
                var now = DateTime.Now;
                bool markdown = _configuration.LogFormat == 1;
                var line = new StringBuilder();
                if (_configuration.LogTimestamps) line.Append('[').Append(now.ToString("HH:mm:ss")).Append("] ");
                if (_configuration.LogChannelNames) line.Append('[').Append(SavedLogChannelLabel(kind)).Append("] ");
                if (sender.Length > 0) line.Append(sender).Append(": ");
                line.Append(text);
                string directory = ChatLogDirectory;
                Directory.CreateDirectory(directory);
                string stem = _configuration.LogSplit == 1
                    ? (_logSession ??= now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "_" + Guid.NewGuid().ToString("N")[..8])
                    : now.ToString("yyyy-MM-dd");
                string path = Path.Combine(directory, stem + (markdown ? ".md" : ".txt"));
                File.AppendAllText(path, (markdown ? EscapeLogMarkdown(line.ToString()) + "  " : line.ToString()) + Environment.NewLine, Encoding.UTF8);
                _logError = string.Empty;
            }
            catch (Exception e)
            {
                // A failed write must never interrupt chat processing or bubble rendering.
                if (_logError.Length == 0) Services.PluginLog.Warning("Chat log write failed: " + e.GetType().Name);
                _logError = "Could not save chat logs: " + e.Message;
            }
        }

        private void SetChatLogging(bool enabled)
        {
            _configuration.LogChat = enabled;
            _logSession = null;
            _logError = string.Empty;
            SaveConfig();
        }

        private void OpenChatLogs()
        {
            try
            {
                Directory.CreateDirectory(ChatLogDirectory);
                Process.Start(new ProcessStartInfo(ChatLogDirectory) { UseShellExecute = true });
            }
            catch (Exception e) { _logError = "Could not open logs folder: " + e.Message; }
        }

        private void DrawChatLogging()
        {
            lock (_chatLock)
            {
                ImGui.Text("Chat Logging");
                bool enabled = _configuration.LogChat;
                if (ImGui.Checkbox("Enable chat logging", ref enabled)) SetChatLogging(enabled);
                ImGui.TextWrapped("Saves new chat messages locally. Logging is independent of bubble visibility in all-chat mode.");
                if (!ImGui.CollapsingHeader("Chat logging settings")) return;
                bool changed = false;
                int scope = _configuration.LogScope;
                changed |= ImGui.RadioButton("All chat from selected channels", ref scope, 0);
                changed |= ImGui.RadioButton("Only messages eligible for chat bubbles", ref scope, 1);
                _configuration.LogScope = scope;
                var available = _order.Where(c => c != XivChatType.None).Distinct().ToArray();
                _configuration.LogChannels ??= new();
                if (ImGui.Button("Select all##LogChannels")) { _configuration.LogChannels = available.ToList(); changed = true; }
                ImGui.SameLine();
                if (ImGui.Button("Clear##LogChannels")) { _configuration.LogChannels.Clear(); changed = true; }
                if (ImGui.CollapsingHeader("Channels to record"))
                {
                    ImGui.Columns(2);
                    foreach (var kind in available)
                    {
                        bool selected = _configuration.LogChannels.Contains(kind);
                        if (ImGui.Checkbox(LogChannelLabel(kind) + "##Log" + (int)kind, ref selected))
                        {
                            if (selected) _configuration.LogChannels.Add(kind);
                            else _configuration.LogChannels.Remove(kind);
                            changed = true;
                        }
                        ImGui.NextColumn();
                    }
                    ImGui.Columns(1);
                }
                int format = _configuration.LogFormat;
                changed |= ImGui.RadioButton("Plain text (.txt)", ref format, 0);
                ImGui.SameLine();
                changed |= ImGui.RadioButton("Markdown (.md)", ref format, 1);
                _configuration.LogFormat = format;
                int split = _configuration.LogSplit;
                changed |= ImGui.RadioButton("Split by date", ref split, 0);
                ImGui.SameLine();
                if (ImGui.RadioButton("Split by recording session", ref split, 1)) { changed = true; _logSession = null; }
                _configuration.LogSplit = split;
                bool timestamps = _configuration.LogTimestamps, channels = _configuration.LogChannelNames;
                changed |= ImGui.Checkbox("Include timestamps", ref timestamps);
                changed |= ImGui.Checkbox("Include channel names", ref channels);
                _configuration.LogTimestamps = timestamps;
                _configuration.LogChannelNames = channels;
                _logDirectoryDraft ??= ChatLogDirectory;
                ImGui.Text("Save location");
                ImGui.InputText("##ChatLogDirectory", ref _logDirectoryDraft, 2048);
                if (ImGui.Button("Apply folder"))
                {
                    try
                    {
                        string folder = _logDirectoryDraft.Trim();
                        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Enter an absolute folder path.");
                        folder = Path.GetFullPath(folder);
                        Directory.CreateDirectory(folder);
                        _configuration.LogDirectory = folder;
                        _logDirectoryDraft = folder;
                        _logError = string.Empty;
                        changed = true;
                    }
                    catch (Exception e) { _logError = e.Message; }
                }
                ImGui.SameLine();
                if (ImGui.Button("Reset folder")) { _configuration.LogDirectory = string.Empty; _logDirectoryDraft = DefaultChatLogDirectory; changed = true; }
                ImGui.SameLine();
                if (ImGui.Button("Open Logs Folder")) OpenChatLogs();
                if (changed) SaveConfig();
                if (_logError.Length > 0) ImGui.TextWrapped(_logError);
                ImGui.TextWrapped("Logs may contain private conversations. Keep the folder private and disable logging when not needed.");
            }
        }
    }
}
