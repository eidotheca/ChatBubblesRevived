using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MiniTalk = FFXIVClientStructs.FFXIV.Client.UI.AddonMiniTalk;

namespace ChatBubbles
{
    public unsafe partial class ChatBubbles
    {
        private const int _compactMinWidth = 44;
        private const int _compactHorizontalPad = 13;
        private const int _compactTopPad = 4;
        private const int _compactBottomPad = 9;
        private static string NodeGeometry(AtkResNode* node)
        {
            if (node == null) return "missing";
            return $"id={node->NodeId}, {node->Width}x{node->Height}, xy={node->X:F1},{node->Y:F1}, scale={node->ScaleX:F2},{node->ScaleY:F2}";
        }
        private static string ApplyCompactLayout(AtkTextNode* text, AtkResNode* bg, AtkResNode* tail, bool grownInPlace = false)
        {
            ushort width = 0, height = 0;
            text->GetTextDrawSize(&width, &height);
            var tn = (AtkResNode*)text;
            if (bg == null || bg->NodeId != 5 || tn->NodeId != 3 || width == 0 || height == 0 || width > 500 || height > 600)
                return $"Unexpected geometry; measured={width}x{height}, text node={tn->Width}x{tn->Height}; no changes made.";
            string before = NodeGeometry(bg);
            // Estimate rendered lines from the existing native 17px first-line / 14px step model.
            int visualLines = 1 + Math.Max(0, (int)Math.Round((height - 17) / 14.0));
            bool adjustVertical = visualLines is 8 or 9 or 10 or 11 or 14;
            int contentW = height <= 21 ? (int)width : Math.Max((int)width, (int)tn->Width);
            int extraVerticalPad = adjustVertical ? 3 : 0;
            ushort targetW = (ushort)Math.Max(_compactMinWidth, contentW + 2 * _compactHorizontalPad);
            // Tall native text nodes contain internal vertical whitespace. Preserve the
            // text node size and wrapping; trim only the background around its glyphs.
            int trimTop = !grownInPlace && tn->Height >= 120 ? 13 : 0;
            int trimBottom = !grownInPlace && tn->Height >= 120 ? 10 : 0;
            ushort targetH = (ushort)Math.Max(36, (int)tn->Height + _compactTopPad + _compactBottomPad - trimTop - trimBottom + 2 * extraVerticalPad);
            float bottom = bg->Y + bg->Height;
            if (bg->Width != targetW) bg->SetWidth(targetW);
            if (bg->Height != targetH) bg->SetHeight(targetH);
            float bx = -targetW / 2f, by = bottom - targetH;
            float tx = -(height <= 21 ? width : tn->Width) / 2f - (height <= 21 ? 2f : 0f);
            float ty = by + _compactTopPad - trimTop + extraVerticalPad;
            if (Math.Abs(bg->X - bx) > 0.01f || Math.Abs(bg->Y - by) > 0.01f) bg->SetPositionFloat(bx, by);
            if (Math.Abs(tn->X - tx) > 0.01f || Math.Abs(tn->Y - ty) > 0.01f) tn->SetPositionFloat(tx, ty);
            return $"Measured text={width}x{height}\nBefore: {before}\nAfter: {NodeGeometry(bg)}\nText node: {NodeGeometry(tn)}\nTail: {NodeGeometry(tail)}";
        }
        // Local visibility flags can remain set on a retained native bubble slot.
        // Treat only fully transparent or hidden nodes/ancestors as non-renderable.
        // Do not use animation scale or reject partially faded bubbles.
        private static bool IsEffectivelyVisible(AtkResNode* node)
        {
            if (node == null) return false;
            for (int depth = 0; node != null && depth < 64; depth++, node = node->ParentNode)
                if (!node->IsVisible() || node->Color.A == 0) return false;
            return node == null;
        }
        private HashSet<nint> ExistingMatchingNodes(string message)
        {
            var result = new HashSet<nint>();
            var address = (nint)Services.GameGui.GetAddonByName("_MiniTalk", 1);
            if (address == 0) return result;
            var addon = (MiniTalk*)address;
            string expected = NormalizeSpacing(message);
            foreach (var entry in addon->TalkBubbles)
            {
                var text = entry.BubbleTextNode;
                var root = entry.BubbleResNode;
                if (text != null && root != null && IsEffectivelyVisible(root) && IsEffectivelyVisible((AtkResNode*)text) && MatchesLayoutText(NativeNodePlain(text), message))
                    result.Add((nint)text);
            }
            return result;
        }
        // A native slot may stay visible across a new request for the same text.
        // Recover only a unique exact match after the requested actor balloon is active.
        private bool CanRecoverExcludedNode(NativeTrack track, Character* character,
            AtkTextNode* text, nint addon)
        {
            // An arbitrary delay exposes the default style even when ownership
            // can already be validated in this draw pass.
            if (track.Active == null || track.Closing ||
                character->YellBalloon.State != FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Active)
                return false;
            string expected = NormalizeSpacing(track.Active.Text);
            if (expected.Length == 0 ||
                !string.Equals(NormalizeSpacing(character->YellBalloon.Text.ToString()), expected, StringComparison.Ordinal) ||
                !string.Equals(NormalizeSpacing(NativeNodePlain(text)), expected, StringComparison.Ordinal))
                return false;
            foreach (var other in _nativeTracks.Values)
                if (!ReferenceEquals(other, track) && other.Active != null &&
                    other.LastLayoutAddon == addon && other.LastLayoutNode == (nint)text)
                    return false;
            // NPCs and other players can also own native yell balloons. Do not
            // reclaim a preexisting slot if another actor has matching dialogue.
            foreach (var actor in Services.ObjectTable.OfType<ICharacter>())
            {
                if (actor.Address == nint.Zero || actor.Address == (nint)character) continue;
                var other = (Character*)actor.Address;
                if (other->YellBalloon.Character != other ||
                    other->YellBalloon.State == FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Inactive)
                    continue;
                if (MatchesLayoutText(other->YellBalloon.Text.ToString(), track.Active.Text)) return false;
            }
            return true;
        }
        // Identical plain single-line messages can share geometry without assigning ownership.
        private bool TryApplyAmbiguousGeometry(NativeTrack[] tracks, HashSet<nint> nodes, nint address)
        {
            if (tracks.Length < 2 || nodes.Count != tracks.Length) return false;
            var expected = tracks[0].Active!.Text;
            if (expected.Length == 0 || expected.Length > 40 || expected.Any(c => c < ' ' || c > '~')) return false;
            if (tracks.Any(t => t.Active == null || t.Closing || t.GrownInPlace ||
                t.Active.StackParts != null || IsNativeEmote(t.Active.Channel) ||
                !string.Equals(t.Active.Text, expected, StringComparison.Ordinal))) return false;
            var actors = new HashSet<uint>();
            foreach (var actor in Services.ObjectTable.OfType<ICharacter>())
            {
                if (actor.Address == nint.Zero) continue;
                var owner = (Character*)actor.Address;
                if (owner->YellBalloon.Character != owner ||
                    owner->YellBalloon.State == FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Inactive ||
                    !MatchesLayoutText(owner->YellBalloon.Text.ToString(), expected)) continue;
                // Geometry does not need fully active actor state. Visible matching nodes
                // are validated below; ownership and speaker-specific styling remain unchanged.
                if (!string.Equals(owner->YellBalloon.Text.ToString(), expected, StringComparison.Ordinal) ||
                    actor is not IPlayerCharacter player ||
                    !tracks.Any(t => t.Active!.Id == player.EntityId && t.Active.Name == player.Name.TextValue) ||
                    !actors.Add(player.EntityId)) return false;
            }
            if (actors.Count != tracks.Length) return false;
            // Validate every candidate before touching any of them.
            int ready = 0;
            foreach (var entry in ((MiniTalk*)address)->TalkBubbles)
            {
                var text = entry.BubbleTextNode;
                if (text == null || !nodes.Contains((nint)text)) continue;
                var root = entry.BubbleResNode;
                var bg = (AtkResNode*)entry.BubbleNineGridNode;
                var tail = (AtkResNode*)entry.BubbleImageNode;
                if (root == null || bg == null || tail == null || !IsEffectivelyVisible(root) || !IsEffectivelyVisible((AtkResNode*)text) ||
                    text->NodeId != 3 || bg->NodeId != 5 || tail->NodeId != 4 ||
                    ((AtkResNode*)text)->ParentNode != root || bg->ParentNode != root || tail->ParentNode != root ||
                    !string.Equals(NativeNodePlain(text), expected, StringComparison.Ordinal)) return false;
                ushort w = 0, h = 0;
                text->GetTextDrawSize(&w, &h);
                if (w == 0 || w > 192 || h == 0 || h > 21 || text->Height >= 120) return false;
                ready++;
            }
            if (ready != nodes.Count) return false;
            foreach (var entry in ((MiniTalk*)address)->TalkBubbles)
            {
                var text = entry.BubbleTextNode;
                if (text == null || !nodes.Contains((nint)text)) continue;
                var root = entry.BubbleResNode;
                var bg = (AtkResNode*)entry.BubbleNineGridNode;
                var tail = (AtkResNode*)entry.BubbleImageNode;
                RestoreScaleForLayout(root, text, bg, tail, address);
                ApplyCompactLayout(text, bg, tail);
                ApplyNativeScale(root, text, bg, tail, address);

            }
            // Do not mark LayoutDone or claim a node: speaker-specific styling still needs ownership.
            return true;
        }
        private void ApplyActiveNativeSpacing(NativeTrack track, Character* character, long now)
        {
            // The game owns the movement/anchor update. Only alter visual geometry
            // in the draw pass, after the native position has been calculated.
            if (!_nativeColorDrawPass || track.Active == null || track.Closing) return;
            if (_nativeColorDrawPass) _nativeColorStatus = $"Waiting for layout: {track.Active.Channel}";
            if (!MatchesLayoutText(character->YellBalloon.Text.ToString(), track.Active.Text))
            { RecordLayoutWait(track, now, $"Actor text mismatch (expected {track.Active.Text.Length}, actual {character->YellBalloon.Text.ToString().Length} chars)"); return; }
            var address = (nint)Services.GameGui.GetAddonByName("_MiniTalk", 1);
            if (address == 0) return;
            var addon = (MiniTalk*)address;
            var matchingTracks = _nativeTracks.Values.Where(t => t.Active != null &&
                MatchesLayoutText(t.Active.Text, track.Active.Text)).ToArray();
            var matchingNodes = ExistingMatchingNodes(track.Active.Text);
            // Stored tracks can survive the actor balloon while its UI slot retires.
            // Only bypass a stale-track collision when exactly one visible node and
            // one live matching actor remain. Do not assign an ambiguous visible slot.
            var liveMatchingTracks = matchingTracks.Where(t =>
            {
                if (t.Closing || t.Active == null) return false;
                var item = t.Active;
                var actor = Services.ObjectTable.OfType<IPlayerCharacter>().FirstOrDefault(p => p.EntityId == item.Id && p.Name.TextValue == item.Name);
                if (actor == null || actor.Address == nint.Zero) return false;
                var owner = (Character*)actor.Address;
                return owner->YellBalloon.Character == owner &&
                    owner->YellBalloon.State != FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Inactive &&
                    MatchesLayoutText(owner->YellBalloon.Text.ToString(), item.Text);
            }).ToArray();
            bool staleOnly = matchingTracks.Length > 1 && matchingNodes.Count == 1 &&
                liveMatchingTracks.Length == 1 && ReferenceEquals(liveMatchingTracks[0], track);
            if (staleOnly)
            {
                foreach (var actor in Services.ObjectTable.OfType<ICharacter>())
                {
                    if (actor.Address == nint.Zero || actor.Address == (nint)character) continue;
                    var owner = (Character*)actor.Address;
                    if (owner->YellBalloon.Character == owner &&
                        owner->YellBalloon.State != FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Inactive &&
                        MatchesLayoutText(owner->YellBalloon.Text.ToString(), track.Active.Text))
                    { staleOnly = false; break; }
                }
            }

            bool ambiguous = !staleOnly && (matchingTracks.Length != 1 || matchingNodes.Count != 1);
            nint preferred = 0;
            if (ambiguous)
            {
                // Only resolve collisions using current, independently confirmed ownership.
                // Never assign two previously unowned identical slots by iteration order.
                var claimed = new HashSet<nint>();
                foreach (var other in matchingTracks)
                {
                    if (!other.LayoutDone || other.Closing || other.LastLayoutAddon != address ||
                        other.LastLayoutAt < other.OpenedAt || !matchingNodes.Contains(other.LastLayoutNode)) continue;
                    var item = other.Active!;
                    var actor = Services.ObjectTable.OfType<IPlayerCharacter>().FirstOrDefault(p => p.EntityId == item.Id && p.Name.TextValue == item.Name);
                    if (actor == null || actor.Address == nint.Zero) continue;
                    var owner = (Character*)actor.Address;
                    if (owner->YellBalloon.Character != owner ||
                        owner->YellBalloon.State != FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Active ||
                        !MatchesLayoutText(owner->YellBalloon.Text.ToString(), item.Text)) continue;
                    if (!claimed.Add(other.LastLayoutNode))
                    { RecordLayoutWait(track, now, "Conflicting confirmed ownership"); return; }
                    if (ReferenceEquals(other, track)) preferred = other.LastLayoutNode;
                }
                if (preferred == 0 && matchingTracks.Length == matchingNodes.Count &&
                    claimed.Count == matchingTracks.Length - 1)
                {
                    var remaining = matchingNodes.Where(n => !claimed.Contains(n)).ToArray();
                    if (remaining.Length == 1 && !track.PreexistingNodes.Contains(remaining[0]) &&
                        character->YellBalloon.State == FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Active)
                    {
                        // All matching actor balloons must belong to the known tracks.
                        bool foreign = false;
                        foreach (var actor in Services.ObjectTable.OfType<ICharacter>())
                        {
                            if (actor.Address == nint.Zero) continue;
                            var owner = (Character*)actor.Address;
                            if (owner->YellBalloon.Character != owner ||
                                owner->YellBalloon.State == FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Inactive ||
                                !MatchesLayoutText(owner->YellBalloon.Text.ToString(), track.Active.Text)) continue;
                            if (actor is not IPlayerCharacter player || !matchingTracks.Any(t => t.Active!.Id == player.EntityId && t.Active.Name == player.Name.TextValue))
                            { foreign = true; break; }
                        }
                        if (!foreign) preferred = remaining[0];
                    }
                }
                if (preferred == 0)
                {
                    if (TryApplyAmbiguousGeometry(matchingTracks, matchingNodes, address))
                    {
                        _nativeLayoutStatus = "Applied geometry-only fallback; ownership unresolved";
                        return;
                    }
                    RecordLayoutWait(track, now, "Ambiguous active chat text; no confirmed ownership resolution");
                    return;
                }
            }
            int matches = 0;
            AtkTextNode* target = null;
            AtkResNode* scaleRoot = null;
            AtkResNode* background = null;
            AtkResNode* tail = null;
            bool excluded = false;
            foreach (var entry in addon->TalkBubbles)
            {
                var text = entry.BubbleTextNode;
                var root = entry.BubbleResNode;
                if (text == null || root == null) continue;
                if (!IsEffectivelyVisible(root) || !IsEffectivelyVisible((AtkResNode*)text) || !MatchesLayoutText(NativeNodePlain(text), track.Active.Text))
                { track.PreexistingNodes.Remove((nint)text); continue; }
                if (preferred != 0 && (nint)text != preferred) continue;
                matches++;
                excluded = track.PreexistingNodes.Contains((nint)text);
                target = text;
                scaleRoot = root;
                background = (AtkResNode*)entry.BubbleNineGridNode;
                tail = (AtkResNode*)entry.BubbleImageNode;
            }
            if (matches != 1 || target == null)
            { RecordLayoutWait(track, now, $"Matching nodes={matches}; eligible={target != null}; excluded={track.PreexistingNodes.Count}; expected chars={track.Active.Text.Length}"); return; }
            // A matched slot can be visible before its first text measurement is ready.
            // Validate the child hierarchy independently of the compact layout result.
            if (background == null || tail == null || target->NodeId != 3 ||
                background->NodeId != 5 || tail->NodeId != 4 ||
                ((AtkResNode*)target)->ParentNode != scaleRoot || background->ParentNode != scaleRoot ||
                tail->ParentNode != scaleRoot)
            { RecordLayoutWait(track, now, "Native children not ready or unsupported hierarchy"); return; }
            if (excluded)
            {
                if (!CanRecoverExcludedNode(track, character, target, address))
                { RecordLayoutWait(track, now, $"Matching nodes=1; eligible=False; excluded={track.PreexistingNodes.Count}; recovery waiting"); return; }
                track.PreexistingNodes.Remove((nint)target);
                if (_debug) Services.PluginLog.Debug("Chat Bubbles: Recovered unique preexisting native bubble match.");
            }
            RestoreScaleForLayout(scaleRoot, target, background, tail, address);
            ApplyNativeEmoteStyle(target, track.Active);
            EnsureMixedNativeText(target, track.Active);
            var result = ApplyCompactLayout(target, background, tail, track.GrownInPlace);
            track.LayoutDone = !result.StartsWith("Unexpected", StringComparison.Ordinal);
            // Color and size do not require a successful text measurement. Retry
            // compact spacing on every draw while the same message is visible.
            ApplyNativeScale(scaleRoot, target, background, tail, address);
            try { ApplyNativeColors(target, background, tail, track.Active.Channel); }
            catch (Exception e) { _nativeColorStatus = "Color failed: " + e.GetType().Name; }
            if (track.LayoutDone)
            {
                if (_debug && ambiguous && track.LastLayoutNode != (nint)target)
                    Services.PluginLog.Debug("Chat Bubbles: Resolved identical active text using confirmed node ownership.");
                track.LastLayoutNode = (nint)target;
                track.LastLayoutAddon = address;
                track.LastLayoutAt = now;
                _recentNativeNodes[track.Active.Id] = (address, (nint)target, now);
            }
            if (track.LayoutDone) _nativeLayoutStatus = $"Applied ({track.Active.Channel}): {background->Width}x{background->Height}; text {target->Width}x{target->Height}; text Y={((AtkResNode*)target)->Y:F1}; background Y={background->Y:F1}; tall trim={(!track.GrownInPlace && target->Height >= 120 ? 23 : 0)}";
            else RecordLayoutWait(track, now, result);
        }
        // Measure candidate text without writing it into the visible node.
        private static void MeasureCandidate(AtkTextNode* node, string value, ushort* width, ushort* height)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(value + "\0");
            fixed (byte* ptr = bytes) node->GetTextDrawSize(width, height, ptr);
        }
        // Find the first displayed line using the native font and wrap width.
        private static int FirstWrappedLineEnd(AtkTextNode* node, string value, int singleLineHeight)
        {
            int newline = value.IndexOf('\n');
            string paragraph = newline < 0 ? value : value[..newline];
            if (paragraph.Length == 0) return Math.Min(value.Length, 1);
            var boundaries = System.Globalization.StringInfo.ParseCombiningCharacters(paragraph);
            int lo = 1, hi = boundaries.Length, fit = 0;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                int end = mid == boundaries.Length ? paragraph.Length : boundaries[mid];
                ushort w = 0, h = 0;
                MeasureCandidate(node, paragraph[..end], &w, &h);
                if (h > 0 && h <= singleLineHeight && w <= node->Width)
                { fit = end; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (fit >= paragraph.Length) return newline < 0 ? paragraph.Length : newline + 1;
            if (fit == 0) fit = boundaries.Length > 1 ? boundaries[1] : paragraph.Length;
            // Prefer a word boundary, as the native word wrapper does. For an
            // unbroken word, retain the measured grapheme boundary instead.
            if (fit < paragraph.Length && !char.IsWhiteSpace(paragraph[fit]))
            {
                int space = fit - 1;
                while (space > 0 && !char.IsWhiteSpace(paragraph[space])) space--;
                if (space > 0) fit = space + 1;
            }
            while (fit < paragraph.Length && char.IsWhiteSpace(paragraph[fit])) fit++;
            return fit;
        }
        private static NativeMessage BoundExpiredStack(NativeMessage item)
        {
            var parts = new List<string>(item.StackParts ?? new[] { item.Text });
            var styles = new List<bool>(item.StackItalics ?? new[] { IsNativeEmote(item.Channel) });
            var originals = new List<byte[]>(item.OriginalParts);
            while (originals.Count < parts.Count) originals.Add(Array.Empty<byte>());
            // No live native measurement is available after retirement. Keep the
            // newest suffix, cutting on grapheme/word boundaries rather than
            // evicting a whole long message merely because of the character cap.
            while (parts.Count > 1 && string.Join("\n", parts).Length > MaxStackCharacters)
            {
                int excess = string.Join("\n", parts).Length - MaxStackCharacters;
                var first = parts[0];
                if (excess >= first.Length) { parts.RemoveAt(0); styles.RemoveAt(0); originals.RemoveAt(0); continue; }
                var boundaries = System.Globalization.StringInfo.ParseCombiningCharacters(first);
                int cut = boundaries.FirstOrDefault(b => b >= excess);
                if (cut == 0) { parts.RemoveAt(0); styles.RemoveAt(0); originals.RemoveAt(0); continue; }
                int space = first.IndexOf(' ', cut);
                if (space >= 0 && space - cut <= 24) cut = space + 1;
                parts[0] = first[cut..].TrimStart();
                if (parts[0].Length == 0) { parts.RemoveAt(0); styles.RemoveAt(0); originals.RemoveAt(0); }
            }
            var retained = string.Join("\n", parts);
            var bounded = LimitNativeText(retained);
            var colors = GetLinkMarkerColors(item, string.Join("\n", item.StackParts ?? new[] { item.Text }));
            return item with { Text = bounded, StackParts = parts.ToArray(), StackItalics = styles.ToArray(), OriginalParts = originals.ToArray(),
                LinkMarkerColors = colors.TakeLast(CountLinkMarkers(retained)).Take(CountLinkMarkers(bounded)).ToArray() };
        }
        // Measure one visual line at a time. Candidate GetTextDrawSize does not
        // guarantee the same wrapping as SetText/ApplyTextFlow on the live node.
        private static NativeMessage FitRollingStack(AtkTextNode* node, NativeMessage next)
        {
            var parts = new List<string>();
            var styles = new List<bool>();
            var originals = new List<byte[]>();
            var sources = next.StackParts ?? new[] { next.Text };
            for (int partIndex = 0; partIndex < sources.Length; partIndex++)
            {
                var lines = new List<string>();
                string remaining = sources[partIndex];
                while (remaining.Length > 0)
                {
                    int end = FirstWrappedLineEnd(node, remaining, 21);
                    if (end <= 0) break;
                    lines.Add(remaining[..end].TrimEnd());
                    remaining = remaining[end..].TrimStart(' ', '\t');
                }
                if (lines.Count > 0) { originals.Add(partIndex < next.OriginalParts.Length ? next.OriginalParts[partIndex] : Array.Empty<byte>()); parts.Add(string.Join("\n", lines)); styles.Add(next.StackItalics is { } flags && partIndex < flags.Length ? flags[partIndex] : IsNativeEmote(next.Channel)); }
            }
            while (parts.Count > 0)
            {
                string joined = string.Join("\n", parts);
                if (joined.Length <= MaxStackCharacters && joined.Count(c => c == '\n') < MaxStackVisualLines)
                    return next with { Text = joined, StackParts = parts.ToArray(), StackItalics = styles.ToArray(), OriginalParts = originals.ToArray(),
                        LinkMarkerColors = GetLinkMarkerColors(next, string.Join("\n", sources)).TakeLast(CountLinkMarkers(joined)).ToArray() };
                int split = parts[0].IndexOf('\n');
                if (split >= 0) parts[0] = parts[0][(split + 1)..];
                else if (parts.Count > 1) { parts.RemoveAt(0); styles.RemoveAt(0); originals.RemoveAt(0); }
                else return BoundExpiredStack(next);
            }
            return BoundExpiredStack(next);
        }
        private string _stackWaitReason = "No stack update yet.";
        private bool StackWait(string reason) { _stackWaitReason = reason; return false; }
        // Only mutate an already confirmed, uniquely matched, visible slot. Never
        // allocate a second bubble or change the actor attachment during a stack.
        private bool TryGrowNativeBubble(NativeTrack track, Character* character, NativeMessage next, long now)
        {
            if (track.Active == null || !track.LayoutDone || track.LastLayoutNode == 0) return StackWait("No confirmed active layout");
            if (!MatchesLayoutText(character->YellBalloon.Text.ToString(), track.Active.Text)) return StackWait("Actor text mismatch");
            if (ExistingMatchingNodes(track.Active.Text).Count != 1) return StackWait("Active UI text not uniquely matched");
            if (ExistingMatchingNodes(next.Text).Any(n => n != track.LastLayoutNode)) return StackWait("New text matches another visible node");
            if (_nativeTracks.Values.Count(t => t.Active != null && MatchesLayoutText(t.Active.Text, track.Active.Text)) != 1) return StackWait("Ambiguous active tracks");
            var address = (nint)Services.GameGui.GetAddonByName("_MiniTalk", 1);
            if (address == 0 || address != track.LastLayoutAddon) return StackWait("Addon changed");
            foreach (var entry in ((MiniTalk*)address)->TalkBubbles)
            {
                var text = entry.BubbleTextNode;
                var root = entry.BubbleResNode;
                var bg = (AtkResNode*)entry.BubbleNineGridNode;
                if (text == null || (nint)text != track.LastLayoutNode || root == null || bg == null ||
                    !IsEffectivelyVisible(root) || !IsEffectivelyVisible((AtkResNode*)text) || bg->NodeId != 5 || text->NodeId != 3 ||
                    !MatchesLayoutText(NativeNodePlain(text), track.Active.Text)) continue;
                RestoreScaleForLayout(root, text, bg, (AtkResNode*)entry.BubbleImageNode, address);
                var oldW = text->Width; var oldH = text->Height;
                var oldText = text->NodeText.AsSpan().ToArray();
                var oldFlags = text->TextFlags;
                // Measure candidates without modifying visible text. Use a
                // normal native wrapping width before fitting the compact geometry.
                const ushort wrapWidth = 192;
                text->SetWidth(wrapWidth);
                text->SetHeight(600);
                next = FitRollingStack(text, next);
                ushort w = 0, h = 0;
                SetNativeStackText(text, next);
                text->GetTextDrawSize(&w, &h);
                if (w == 0 || h == 0 || w > wrapWidth + 2 || h > 570)
                {
                    text->SetWidth(oldW); text->SetHeight(oldH); text->SetText(oldText); text->TextFlags = oldFlags;
                    return StackWait($"Live text measurement {w}x{h}; chars={next.Text.Length}; lines={next.Text.Count(c => c == '\n') + 1}");
                }
                // Do not narrow a multiline wrap box if doing so changes the line count.
                text->SetWidth((ushort)Math.Clamp((int)w + 2, 12, (int)wrapWidth));
                ushort fittedW = 0, fittedH = 0;
                text->GetTextDrawSize(&fittedW, &fittedH);
                if (fittedH != h || fittedW > text->Width) text->SetWidth(wrapWidth);
                // Explicit line breaks must fit even if native measurement underreports.
                int lineFloor = 17 + 14 * next.Text.Count(c => c == '\n');
                int safeHeight = Math.Max((int)h, lineFloor) + (h <= 21 ? 4 : 10);
                if (safeHeight > 590)
                {
                    text->SetWidth(oldW); text->SetHeight(oldH); text->SetText(oldText); text->TextFlags = oldFlags;
                    return StackWait($"Safe height exceeded: {safeHeight}");
                }
                text->SetHeight((ushort)safeHeight);
                character->YellBalloon.Text.SetString(next.Text);
                character->YellBalloon.PlayTimer = (float)Math.Clamp(_timer, 1, 60);
                track.Active = next;
                track.GrownInPlace = true;
                track.OpenedAt = now;
                track.PreexistingNodes.Remove((nint)text);
                ApplyActiveNativeSpacing(track, character, now);
                _stackWaitReason = "In-place update committed";
                return true;
            }
            return StackWait("Previously owned text node not visible or changed");
        }
        private string _nativeLayoutStatus = "Waiting for native chat.";
        private string _nativePersistentFailure = "None recorded.";
        private void RecordLayoutWait(NativeTrack track, long now, string reason)
        {
            _nativeLayoutStatus = "Waiting: " + reason;
            if (now - track.OpenedAt >= 1000)
                _nativePersistentFailure = $"{track.Active?.Channel}: {reason}; age={now - track.OpenedAt}ms; previously applied={track.LayoutDone}";
        }
        private static string CompactMatchKey(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c != '\0' && c != '\u200b' && c != '\u00ad'));
        private static bool MatchesNativeText(string actual, string expected)
        {
            var a = CompactMatchKey(actual);
            var b = CompactMatchKey(expected);
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            // Game may truncate long strings; only accept a substantial matching prefix.
            a = a.TrimEnd('…');
            if (a.EndsWith("...", StringComparison.Ordinal)) a = a[..^3];
            return a.Length >= 48 && a.Length < b.Length && b.StartsWith(a, StringComparison.Ordinal);
        }
        // Layout matching only: retain strict ownership checks for closing balloons.
        private static string LayoutMatchKey(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && c != '\u200b' && c != '\u00ad' && c != '\ufeff')
            .Select(c => c switch { '\u2018' or '\u2019' => '\'', '\u201c' or '\u201d' => '"', _ => c }));
        private static bool MatchesLayoutText(string actual, string expected)
        {
            if (MatchesNativeText(actual, expected)) return true;
            var a = LayoutMatchKey(actual);
            var b = LayoutMatchKey(expected);
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            // Require a substantial shared prefix, with uniqueness checks at both call sites.
            // A long game-rendered message may be truncated or transformed after the prefix.
            const int prefixLength = 96;
            return a.Length >= prefixLength && b.Length >= prefixLength &&
                a.AsSpan(0, prefixLength).SequenceEqual(b.AsSpan(0, prefixLength));
        }
        // During retirement, the actor's balloon text may already be cleared.
        // Only style the previously confirmed, still-visible UI node, never a new match.
        private void ApplyRetiringNativeStyle(NativeTrack track)
        {
            if (track.Active == null || !track.LayoutDone || track.LastLayoutNode == 0) return;
            var address = (nint)Services.GameGui.GetAddonByName("_MiniTalk", 1);
            if (address == 0 || address != track.LastLayoutAddon) return;
            if (_nativeTracks.Values.Count(t => t.Active != null && MatchesLayoutText(t.Active.Text, track.Active.Text)) != 1) return;
            var addon = (MiniTalk*)address;
            if (ExistingMatchingNodes(track.Active.Text).Count != 1) return;
            foreach (var entry in addon->TalkBubbles)
            {
                var text = entry.BubbleTextNode;
                var root = entry.BubbleResNode;
                if (text == null || (nint)text != track.LastLayoutNode || root == null ||
                    !IsEffectivelyVisible(root) || !IsEffectivelyVisible((AtkResNode*)text) ||
                    !MatchesLayoutText(NativeNodePlain(text), track.Active.Text)) continue;
                var background = (AtkResNode*)entry.BubbleNineGridNode;
                var tail = (AtkResNode*)entry.BubbleImageNode;
                RestoreScaleForLayout(root, text, background, tail, address);
                ApplyNativeEmoteStyle(text, track.Active);
                EnsureMixedNativeText(text, track.Active);
                var result = ApplyCompactLayout(text, background, tail, track.GrownInPlace);
                if (!result.StartsWith("Unexpected", StringComparison.Ordinal))
                {
                    ApplyNativeScale(root, text, background, tail, address);
                    ApplyNativeColors(text, background, tail, track.Active.Channel);
                }
                return;
            }
        }
        private void NativeLayoutPreDraw(AddonEvent type, AddonArgs args)
        {
            RestoreNativeColors();
            if (!_switch)
            { RestoreNativeScales(); return; }
            _nativeColorDrawPass = true;
            try
            {
                lock (_chatLock)
                {
                    MaintainNativeScales();
                    foreach (var track in _nativeTracks.Values)
                    {
                        if (track.Active == null) continue;
                        var item = track.Active;
                        if (track.PreexistingNodes.Count > 0)
                            track.PreexistingNodes.IntersectWith(ExistingMatchingNodes(item.Text));
                        var actor = Services.ObjectTable.OfType<IPlayerCharacter>().FirstOrDefault(p => p.EntityId == item.Id && p.Name.TextValue == item.Name);
                        if (actor == null || actor.Address == nint.Zero) continue;
                        var character = (Character*)actor.Address;
                        if (character->YellBalloon.Character != character) continue;
                        if (track.Closing || character->YellBalloon.State == FFXIVClientStructs.FFXIV.Client.Game.NpcYellBalloonState.Inactive ||
                            !MatchesLayoutText(character->YellBalloon.Text.ToString(), item.Text))
                        {
                            ApplyRetiringNativeStyle(track);
                            continue;
                        }
                        ApplyActiveNativeSpacing(track, character, Environment.TickCount64);
                    }
                }
            }
            catch (Exception e) { _nativeLayoutStatus = "Layout failed: " + e.GetType().Name; }
            finally { _nativeColorDrawPass = false; }
        }
        private static string NormalizeSpacing(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }
}
