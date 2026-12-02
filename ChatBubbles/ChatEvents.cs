using Dalamud.Game.Text;
using Dalamud.Game.Chat;
using System.Linq;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Game.ClientState.Objects.SubKinds;
using System;

namespace ChatBubbles
{
    public unsafe partial class ChatBubbles
    {
        private readonly object _chatLock = new();
        private string _speakerResult = "No eligible message yet";
        private void ProcessSpeaker(IHandleableChatMessage message, XivChatType kind)
        {
            bool party = kind == XivChatType.Party || kind == XivChatType.CrossParty;
            if (message.IsHandled || !_channels.Contains(kind) || !_order.Contains(kind) || kind == XivChatType.None)
            {
                _speakerResult = message.IsHandled ? "Skipped: already handled" :
                    !_order.Contains(kind) || kind == XivChatType.None ? "Skipped: unsupported channel" : "Skipped: channel disabled";
                if (party && _debug) Services.PluginLog.Information($"Chat Bubbles party: {kind}, handled={message.IsHandled}, enabled={_channels.Contains(kind)}");
                return;
            }
            try
            {
                var local = Services.ObjectTable.LocalPlayer;
                var payload = message.Sender.Payloads.OfType<PlayerPayload>().FirstOrDefault();
                var name = payload?.PlayerName ?? new string(message.Sender.ToString().Where(c => c < '\uE08F' || c > '\uE0AE').ToArray()).Trim();
                if (kind == XivChatType.Echo) name = local?.Name.TextValue ?? string.Empty;
                if (kind == XivChatType.TellOutgoing) name = local?.Name.TextValue ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name) && !IsNativeEmote(kind)) { _speakerResult = "No sender name"; return; }
                if (party && payload == null)
                {
                    name = new string(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.PrivateUse && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
                    name = System.Text.RegularExpressions.Regex.Replace(name, @"^\s*(?:[\[\(]?[1-8][\]\)]?[:.\-]?\s+)", "").Trim();
                }
                var matches = Services.ObjectTable.OfType<IPlayerCharacter>().Where(p => p.Name.TextValue == name).ToArray();
                if (party && _debug) Services.PluginLog.Information($"Chat Bubbles party: {kind}, payload={payload != null}, visible matches={matches.Length}");
                if (matches.Length != 1 && IsNativeEmote(kind))
                {
                    // Standard emotes may put the actor in the message rather than Sender.
                    // Do not treat an arbitrary player payload as the speaker: it may be the target.
                    string emoteText = message.Message.TextValue.TrimStart();
                    matches = Services.ObjectTable.OfType<IPlayerCharacter>()
                        .Where(p => !string.IsNullOrWhiteSpace(p.Name.TextValue) &&
                            (emoteText == p.Name.TextValue || emoteText.StartsWith(p.Name.TextValue + " ", StringComparison.Ordinal) ||
                             emoteText.StartsWith(p.Name.TextValue + "'", StringComparison.Ordinal) ||
                             emoteText.StartsWith(p.Name.TextValue + "’", StringComparison.Ordinal)))
                        .ToArray();
                    if (matches.Length == 0 && local != null &&
                        (emoteText.StartsWith("You ", StringComparison.Ordinal) || emoteText.StartsWith("Your ", StringComparison.Ordinal)))
                        matches = new[] { local };
                }
                if (matches.Length != 1) { _speakerResult = $"Visible player matches: {matches.Length}"; return; }
                var actor = matches[0];
                var isSelf = local != null && actor.EntityId == local.EntityId;
                if (local == null || !PassNativeSocialFilters(actor, local))
                { _speakerResult = "Speaker matched | blocked by social filter"; return; }
                if (_switch && !(isSelf && _hide))
                {
                    var source = message.Message;
                    var text = source.ToString();
                    if (kind == XivChatType.CustomEmote && !text.StartsWith(actor.Name.TextValue, StringComparison.Ordinal))
                    {
                        string prefix = actor.Name.TextValue + " ";
                        text = prefix + text.TrimStart();
                        var payloads = new System.Collections.Generic.List<Payload> { new TextPayload(prefix) };
                        payloads.AddRange(source.Payloads);
                        source = new SeString(payloads);
                    }
                    RecordChat(message, kind, true);
                    QueueNativeChat(actor.EntityId, actor.Name.TextValue, text, kind, CaptureLinkMarkerColors(source, text), source.Encode());
                    _speakerResult = $"{(isSelf ? "Self" : "Other player")} matched | {(payload != null ? "player payload" : "plain name")} | {(string.IsNullOrWhiteSpace(text) ? "empty text" : "passed to native queue")}";
                }
                else _speakerResult = !_switch ? "Skipped: bubbles disabled" : "Skipped: Hide Your Chat";
            }
            catch (Exception e) { _speakerResult = "Speaker processing error: " + e.GetType().Name; }
        }
        private void OnChatMessage(IHandleableChatMessage message)
        {
            var kind = (XivChatType)message.LogKind;
            lock (_chatLock)
            {
                RecordChat(message, kind, false);
                ProcessSpeaker(message, kind);
                if (_debug)
                {
                    Services.PluginLog.Debug($"Chat Bubbles: {kind} ({(int)kind}) | handled={message.IsHandled} | enabled={_channels.Contains(kind)} | {_speakerResult}");
                }
            }
        }
    }
}
