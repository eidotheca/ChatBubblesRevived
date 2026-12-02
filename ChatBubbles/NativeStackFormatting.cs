using System;
using Dalamud.Game.Text;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using FFXIVClientStructs.FFXIV.Component.GUI;
namespace ChatBubbles
{
    public unsafe partial class ChatBubbles
    {
        private static string NativeNodePlain(AtkTextNode* node)
        {
            var bytes = node->NodeText.AsSpan();
            return bytes.IndexOf((byte)2) < 0 ? node->NodeText.ToString() : SeString.Parse(bytes).TextValue;
        }
        private static bool MixedNativeStyle(NativeMessage message) =>
            message.StackParts is { } parts && message.StackItalics is { } flags &&
            parts.Length == flags.Length && flags.Any(x => x) && flags.Any(x => !x) &&
            string.Join("\n", parts) == message.Text;
        private static byte[] EncodeMixedNativeText(NativeMessage message)
        {
            var payloads = new List<Payload>();
            for (int i = 0; i < message.StackParts!.Length; i++)
            {
                if (i > 0) payloads.Add(new TextPayload("\n"));
                payloads.Add(new EmphasisItalicPayload(message.StackItalics![i]));
                payloads.Add(new TextPayload(message.StackParts[i]));
                payloads.Add(EmphasisItalicPayload.ItalicsOff);
            }
            return new SeString(payloads).Encode();
        }
        private static bool HasAutoTranslateMarkers(string value) =>
            value.Contains('\uE040') || value.Contains('\uE041');

        private const char LinkMarker = (char)SeIconChar.LinkMarker;
        // RGBA byte order expected by Lumina on Windows: 0xAABBGGRR.
        // Used only if the original chat payload does not supply a visible color.
        private const uint DefaultLinkColor = 0xFF3B96E8;
        private static int CountLinkMarkers(string value) => value.Count(c => c == LinkMarker);
        private static bool HasSpecialMarkers(string value) =>
            HasAutoTranslateMarkers(value) || value.Contains(LinkMarker);

        private static uint[] CaptureLinkMarkerColors(SeString source, string plain)
        {
            int expected = CountLinkMarkers(plain);
            if (expected == 0) return Array.Empty<uint>();
            var colors = new List<uint>(expected);
            var foreground = new Stack<uint>();
            foreach (var payload in source.Payloads)
            {
                if (payload is UIForegroundPayload color)
                {
                    if (color.IsEnabled)
                    {
                        uint rgba = DefaultLinkColor;
                        try { rgba = color.ABGR; } catch { /* Unknown color key: use fallback. */ }
                        foreground.Push(rgba);
                    }
                    else if (foreground.Count > 0) foreground.Pop();
                }
                else if (payload is ITextProvider provider && provider.Text is { } content)
                {
                    foreach (char c in content)
                        if (c == LinkMarker)
                            colors.Add(foreground.Count > 0 ? foreground.Peek() : DefaultLinkColor);
                }
            }
            // Do not assign a color to the wrong marker if an unsupported payload
            // expands to different visible text than the individual payloads.
            return colors.Count == expected ? colors.ToArray() : Enumerable.Repeat(DefaultLinkColor, expected).ToArray();
        }

        private static uint[] GetLinkMarkerColors(NativeMessage message, string value)
        {
            int count = CountLinkMarkers(value);
            // Old bounded stacks can retain longer StackParts than Text. Preserve
            // the known prefix and fill only the unknown remainder with fallback.
            return message.LinkMarkerColors.Take(count)
                .Concat(Enumerable.Repeat(DefaultLinkColor, Math.Max(0, count - message.LinkMarkerColors.Length))).ToArray();
        }

        // Preserve plain text for matching. Render only visual marker styles, not link actions.
        private static void AppendMarkerColors(Lumina.Text.SeStringBuilder builder, string value, uint[] linkColors, ref int linkIndex)
        {
            int start = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c != '\uE040' && c != '\uE041' && c != LinkMarker) continue;
                if (i > start) builder.Append(value[start..i]);
                if (c == '\uE040') builder.PushColorRgba(64, 190, 80, 255);
                else if (c == '\uE041') builder.PushColorRgba(220, 65, 65, 255);
                else
                {
                    builder.PushColorRgba(linkIndex < linkColors.Length ? linkColors[linkIndex] : DefaultLinkColor);
                    linkIndex++;
                }
                builder.Append(c.ToString());
                builder.PopColor();
                start = i + 1;
            }
            if (start < value.Length) builder.Append(value[start..]);
        }
        private static byte[] EncodeAutoTranslateText(NativeMessage message)
        {
            using var rented = new Dalamud.Utility.RentedSeStringBuilder();
            var builder = rented.Builder;
            var linkColors = GetLinkMarkerColors(message, message.Text);
            int linkIndex = 0;
            if (MixedNativeStyle(message))
            {
                for (int i = 0; i < message.StackParts!.Length; i++)
                {
                    if (i > 0) builder.Append("\n");
                    builder.AppendSetItalic(message.StackItalics![i]);
                    AppendMarkerColors(builder, message.StackParts[i], linkColors, ref linkIndex);
                    builder.AppendSetItalic(false);
                }
            }
            else AppendMarkerColors(builder, message.Text, linkColors, ref linkIndex);
            return builder.ToReadOnlySeString().Data.ToArray();
        }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NativeMessage, byte[]> RenderCache = new();

        // Reflow changes whitespace and rolling stacks remove a prefix. Match the
        // non-whitespace characters before projecting original visual payloads.
        private static bool TryProjectOriginal(byte[] original, string target, List<Payload> output)
        {
            if (original.Length == 0) return false;
            var source = SeString.Parse(original.AsSpan());
            string visible = string.Concat(source.Payloads.OfType<ITextProvider>().Select(p => p.Text));
            if (visible != source.TextValue) return false;
            string key = string.Concat(visible.Where(c => !char.IsWhiteSpace(c)));
            var positions = Enumerable.Range(0, target.Length).Where(i => !char.IsWhiteSpace(target[i])).ToArray();
            string targetKey = string.Concat(positions.Select(i => target[i]));
            if (targetKey.Length == 0 || !key.EndsWith(targetKey, StringComparison.Ordinal)) return false;
            int removed = key.Length - targetKey.Length;
            int consumed = 0, cursor = 0, foreground = 0, glow = 0;
            bool italic = false;
            bool itemColorScope = false;
            var result = new List<Payload>();
            foreach (var payload in source.Payloads)
            {
                // The native item link can have an outer UI color/glow pair
                // that is not explicitly closed by UI reset payloads at its end.
                if (payload is ItemPayload)
                    itemColorScope = foreground == 1 && glow == 1;
                if (itemColorScope && payload is RawPayload &&
                    payload.Encode().AsSpan().SequenceEqual(new byte[] { 0x02, 0x27, 0x07, 0xCF, 0x01, 0x01, 0x01, 0xFF, 0x01, 0x03 }))
                {
                    // Close only the captured outer pair, not other formatting.
                    if (foreground == 1 && glow == 1)
                    {
                        result.Add(UIGlowPayload.UIGlowOff);
                        result.Add(UIForegroundPayload.UIForegroundOff);
                        glow--;
                        foreground--;
                    }
                    itemColorScope = false;
                    continue;
                }
                // Never copy chat link actions, commands or unrecognized macros into UI nodes.
                if (payload is UIForegroundPayload fg)
                {
                    if (fg.IsEnabled) { foreground++; result.Add(fg); }
                    else if (foreground > 0) { foreground--; result.Add(fg); }
                    continue;
                }
                if (payload is UIGlowPayload ug)
                {
                    if (ug.IsEnabled) { glow++; result.Add(ug); }
                    else if (glow > 0) { glow--; result.Add(ug); }
                    continue;
                }
                if (payload is EmphasisItalicPayload em)
                { italic = em.IsEnabled; result.Add(em); continue; }
                if (payload is not ITextProvider provider || provider.Text is not { } content) continue;
                int count = content.Count(c => !char.IsWhiteSpace(c));
                consumed += count;
                if (consumed <= removed) continue;
                int boundary = Math.Clamp(consumed - removed, 0, positions.Length);
                int end = boundary == positions.Length ? target.Length : positions[boundary];
                if (end <= cursor) continue;
                string segment = target[cursor..end];
                // Auto-translate is atomic. Do not emit a partial macro after trimming.
                if (payload is AutoTranslatePayload)
                {
                    // Native bubble nodes do not reliably display raw auto-translate
                    // macros (especially when the macro is the entire message).
                    // Keep the original bytes in OriginalParts, but render the
                    // visible glyphs using the previously tested marker encoder.
                    if (segment != content) return false;
                    var fallback = new NativeMessage(0, string.Empty, segment, XivChatType.None, 0);
                    result.AddRange(SeString.Parse(EncodeAutoTranslateText(fallback).AsSpan()).Payloads);
                }
                else if (payload is TextPayload && segment == content) result.Add(payload);
                else result.Add(new TextPayload(segment));
                cursor = end;
            }
            if (cursor != target.Length) return false;
            while (foreground-- > 0) result.Add(UIForegroundPayload.UIForegroundOff);
            while (glow-- > 0) result.Add(UIGlowPayload.UIGlowOff);
            if (italic) result.Add(EmphasisItalicPayload.ItalicsOff);
            // Preserve the existing marker fallback when the source has no explicit
            // foreground payload for a link, or when glyph-only auto-translate was received.
            if (target.Contains(LinkMarker) && !result.OfType<UIForegroundPayload>().Any(f => f.IsEnabled)) return false;
            if (HasAutoTranslateMarkers(target) && !source.Payloads.OfType<AutoTranslatePayload>().Any()) return false;
            if (new SeString(result).TextValue != target) return false;
            output.AddRange(result);
            return true;
        }

        private static byte[] BuildPreservedNativeText(NativeMessage message, bool useColors = true)
        {
            if (!useColors)
                return MixedNativeStyle(message) ? EncodeMixedNativeText(message) : System.Text.Encoding.UTF8.GetBytes(message.Text);
            var parts = message.StackParts is { } stack && string.Join("\n", stack) == message.Text
                ? stack : new[] { message.Text };
            var result = new List<Payload>();
            var colors = GetLinkMarkerColors(message, message.Text);
            int linkOffset = 0;
            bool mixed = MixedNativeStyle(message);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                int linkCount = CountLinkMarkers(part);
                if (i > 0) result.Add(new TextPayload("\n"));
                if (mixed) result.Add(new EmphasisItalicPayload(message.StackItalics![i]));
                bool preserved = false;
                try
                {
                    if (i < message.OriginalParts.Length && (parts.Length > 1 || message.OriginalParts.Length == 1))
                        preserved = TryProjectOriginal(message.OriginalParts[i], part, result);
                }
                catch { /* Unsupported source payload: retain visible text and existing marker fallback. */ }
                if (!preserved)
                {
                    if (HasSpecialMarkers(part))
                    {
                        var fallback = message with { Text = part, StackParts = null, StackItalics = null,
                            LinkMarkerColors = colors.Skip(linkOffset).Take(linkCount).ToArray() };
                        result.AddRange(SeString.Parse(EncodeAutoTranslateText(fallback).AsSpan()).Payloads);
                    }
                    else result.Add(new TextPayload(part));
                }
                if (mixed) result.Add(EmphasisItalicPayload.ItalicsOff);
                linkOffset += linkCount;
            }
            return new SeString(result).Encode();
        }

        private static byte[] PreservedNativeText(NativeMessage message, bool useColors) =>
            useColors ? RenderCache.GetValue(message, m => BuildPreservedNativeText(m)) :
            MixedNativeStyle(message) ? EncodeMixedNativeText(message) : System.Text.Encoding.UTF8.GetBytes(message.Text);

        // The native balloon initially wraps plain text, but rewriting its UI node
        // with a SeString can bypass that flow. Insert the same measured line
        // breaks into the visible text before projecting the original payloads.
        // Do not change the actor text or the active message used for ownership.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NativeMessage, Dictionary<(ushort Width, bool Colors), (string Plain, byte[] Encoded)>> WrappedRenderCache = new();

        private static (string Plain, byte[] Encoded) WrappedNativeText(AtkTextNode* node, NativeMessage message, bool useColors)
        {
            var cache = WrappedRenderCache.GetValue(message, _ => new Dictionary<(ushort Width, bool Colors), (string Plain, byte[] Encoded)>());
            ushort width = node->Width;
            if (cache.TryGetValue((width, useColors), out var cached)) return cached;
            var sources = message.StackParts is { } parts && string.Join("\n", parts) == message.Text
                ? parts : new[] { message.Text };
            var wrapped = new string[sources.Length];
            for (int i = 0; i < sources.Length; i++)
            {
                var lines = new List<string>();
                foreach (string paragraph in sources[i].Split('\n'))
                {
                    string remaining = paragraph;
                    if (remaining.Length == 0) { lines.Add(string.Empty); continue; }
                    while (remaining.Length > 0)
                    {
                        int end = FirstWrappedLineEnd(node, remaining, 21);
                        if (end <= 0 || end > remaining.Length) { lines.Add(remaining); break; }
                        lines.Add(remaining[..end].TrimEnd());
                        remaining = remaining[end..].TrimStart(' ', '\t');
                    }
                }
                wrapped[i] = string.Join("\n", lines);
            }
            var plain = string.Join("\n", wrapped);
            var render = message with { Text = plain, StackParts = wrapped,
                StackItalics = sources.Length == 1 && message.StackItalics?.Length != 1 ? null : message.StackItalics };
            var encoded = BuildPreservedNativeText(render, useColors);
            // Avoid unbounded growth if a native node changes width repeatedly.
            if (cache.Count >= 8) cache.Clear();
            return cache[(width, useColors)] = (plain, encoded);
        }

        private static void ApplyWrappedNativeText(AtkTextNode* text, NativeMessage message, bool useColors)
        {
            if (text->Width == 0) return;
            var render = WrappedNativeText(text, message, useColors);
            if (text->NodeText.AsSpan().SequenceEqual(render.Encoded)) return;
            text->SetText(render.Encoded);
            ushort w = 0, h = 0;
            text->GetTextDrawSize(&w, &h);
            // Prefer readable plain text to overflowing formatted text if a
            // native font or payload still cannot be measured within the node.
            if (w > text->Width + 2)
            {
                // Try the known marker-only encoder before giving up colors.
                if (useColors && HasSpecialMarkers(render.Plain) && !MixedNativeStyle(message))
                {
                    var fallback = message with { Text = render.Plain, StackParts = null, StackItalics = null };
                    var markerBytes = EncodeAutoTranslateText(fallback);
                    text->SetText(markerBytes);
                    text->GetTextDrawSize(&w, &h);
                    if (w > 0 && h > 0 && w <= text->Width + 2)
                    {
                        WrappedRenderCache.GetValue(message, _ => new Dictionary<(ushort Width, bool Colors), (string Plain, byte[] Encoded)>())[(text->Width, useColors)] = (render.Plain, markerBytes);
                        return;
                    }
                }
                text->SetText(render.Plain);
                var plainBytes = System.Text.Encoding.UTF8.GetBytes(render.Plain);
                WrappedRenderCache.GetValue(message, _ => new Dictionary<(ushort Width, bool Colors), (string Plain, byte[] Encoded)>())[(text->Width, useColors)] = (render.Plain, plainBytes);
            }
        }

        private void SetNativeStackText(AtkTextNode* text, NativeMessage message)
        {
            bool italic = message.StackItalics is { Length: > 0 } flags ? flags.All(x => x) : IsNativeEmote(message.Channel);
            text->TextFlags = italic ? text->TextFlags | TextFlags.Italic : text->TextFlags & ~TextFlags.Italic;
            var bytes = PreservedNativeText(message, _useFormattedTextColors);
            if (Array.IndexOf(bytes, (byte)2) < 0) text->SetText(message.Text);
            else ApplyWrappedNativeText(text, message, _useFormattedTextColors);
        }
        private void EnsureMixedNativeText(AtkTextNode* text, NativeMessage message)
        {
            var bytes = PreservedNativeText(message, _useFormattedTextColors);
            if (Array.IndexOf(bytes, (byte)2) < 0)
            {
                // Leave ordinary native text alone. If the checkbox was just turned
                // off, remove existing visual payloads with the same explicit wrapping.
                if (!_useFormattedTextColors && text->NodeText.AsSpan().IndexOf((byte)2) >= 0)
                    ApplyWrappedNativeText(text, message, false);
                return;
            }
            ApplyWrappedNativeText(text, message, _useFormattedTextColors);
        }
    }
}
