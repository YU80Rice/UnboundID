using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace UnboundID.Commands
{
    internal sealed class Rc8RenderedMessage
    {
        public List<string> Pages = new List<string>();
        public bool IsError;
        public int PageCount { get { return Pages.Count; } }
        public string PlainText { get { return string.Join("\n", Pages.ToArray()); } }
    }

    /// <summary>
    /// Pure renderer for RC8 conflict/query/error messages. All dynamic fields are sanitized before
    /// they are placed in rich text; generated commands contain only safe digits/SteamID64/selector.
    /// Pages are packed against the final text length (including static color tags) <= 512 UTF-16
    /// code units; candidate blocks are atomic and commands are never split.
    /// </summary>
    internal static class Rc8ChatRenderer
    {
        internal const int MaxPageLength = 512;
        internal const int ItemNameLimit = 56;
        internal const int SourceNameLimit = 24;
        internal const int AliasLimit = 24;
        internal const string StoreUnavailableReason = "来源编号存储损坏";
        internal const string StoreWarningText = "来源编号存储损坏，需管理员修复；@ 选择器已禁用";

        private const string ColorHeader = "#FFD37A";
        private const string ColorName = "#FFFFFF";
        private const string ColorSource = "#A9C7E8";
        private const string ColorCommand = "#7FE6A0";
        private const string ColorNote = "#A0A0A0";
        private const string ColorError = "#FF8A80";

        internal static Rc8RenderedMessage RenderGiveCandidates(
            Rc8CandidateSet set,
            ushort id,
            Rc8TargetMode targetMode,
            string targetSteamId64,
            bool hasQuantity,
            uint quantity,
            bool rich)
        {
            Rc8CandidateSet candidateSet = set ?? new Rc8CandidateSet();
            List<string> headerLines = new List<string>();
            bool sameSource = candidateSet.Count > 1 && candidateSet.AllSameSource;
            string header;
            if (candidateSet.Count == 0)
            {
                header = "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 未找到对应物品";
            }
            else if (sameSource)
            {
                header = "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 对应 " + candidateSet.Count.ToString(CultureInfo.InvariantCulture) + " 个物品，请选择身份：";
            }
            else if (candidateSet.Count > 1)
            {
                header = "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 对应 " + candidateSet.Count.ToString(CultureInfo.InvariantCulture) + " 个物品，请指定来源：";
            }
            else
            {
                header = "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 对应 1 个物品：";
            }
            headerLines.Add(header);
            if (candidateSet.StoreCorrupted || !candidateSet.StoreHealthy)
            {
                headerLines.Add("来源编号存储损坏，需管理员修复；@ 选择器已禁用");
            }

            List<List<string>> blocks = BuildCandidateBlocks(candidateSet, true, true, false, rich);
            string footer = "本次未发放。";
            if (candidateSet.HasCurrentMapStar) footer += "★ 表示当前地图来源";
            List<string> firstPage = new List<string>();
            foreach (string line in headerLines) firstPage.Add(line);
            Rc8RenderedMessage message = BuildPages(
                firstPage,
                delegate(int page, int total) { return "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 候选（续 " + page.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + " 页）："; },
                blocks,
                footer,
                rich,
                ColorHeader,
                ColorNote);
            return message;
        }

        internal static Rc8RenderedMessage RenderIdQuery(Rc8CandidateSet set, ushort id, bool storeCorrupted, bool rich)
        {
            return RenderIdQuery(set, id, storeCorrupted, !storeCorrupted, rich);
        }

        internal static Rc8RenderedMessage RenderIdQuery(Rc8CandidateSet set, ushort id, bool storeCorrupted, bool storeHealthy, bool rich)
        {
            Rc8CandidateSet candidateSet = set ?? new Rc8CandidateSet();
            bool unhealthyStore = storeCorrupted || !storeHealthy;
            // Minor-4: the independent unhealthy gate is combined with the set flags for the
            // warning/builder; the builder itself also ORs the set flags so no view state or
            // caller omission can leak selection codes/commands.
            bool storeGate = unhealthyStore || candidateSet.StoreCorrupted || !candidateSet.StoreHealthy;
            List<string> headerLines = new List<string>();
            if (candidateSet.Count == 0)
            {
                headerLines.Add("[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 未找到对应物品。");
            }
            else
            {
                headerLines.Add("[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 对应 " + candidateSet.Count.ToString(CultureInfo.InvariantCulture) + " 个物品（仅查询，未发放）：");
            }
            if (storeGate)
            {
                headerLines.Add(StoreWarningText);
            }

            List<List<string>> blocks = BuildCandidateBlocks(candidateSet, true, true, unhealthyStore, rich);
            string queryFooter = (candidateSet.Count > 0 && candidateSet.HasCurrentMapStar) ? "★ 表示当前地图来源" : string.Empty;
            return BuildPages(
                headerLines,
                delegate(int page, int total) { return "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 查询（续 " + page.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + " 页）："; },
                blocks,
                queryFooter,
                rich,
                ColorHeader,
                ColorNote);
        }

        internal static Rc8RenderedMessage RenderIdTable(Rc8IdTableData table, bool rich)
        {
            Rc8IdTableData data = table ?? new Rc8IdTableData();
            bool corrupt = data.StoreCorrupted || !data.StoreHealthy;
            List<string> headerLines = new List<string>();
            headerLines.Add("[无界ID] 本服来源编号（短号仅本服；完整工坊 ID 见括号）：");
            if (corrupt)
            {
                headerLines.Add("来源编号存储损坏，需管理员修复；@ 选择器已禁用");
            }

            List<List<string>> blocks = new List<List<string>>();
            bool hasVanilla = false;
            for (int index = 0; index < data.Rows.Count; index++)
            {
                Rc8IdTableRow row = data.Rows[index];
                if (row == null) continue;
                if (row.IsVanilla)
                {
                    hasVanilla = true;
                    blocks.Add(new List<string> { Colorize("@0 原版（Vanilla 内置资源）", ColorNote, rich) });
                }
            }
            if (!hasVanilla)
            {
                blocks.Insert(0, new List<string> { Colorize("@0 原版（Vanilla 内置资源）", ColorNote, rich) });
            }

            for (int index = 0; index < data.Rows.Count; index++)
            {
                Rc8IdTableRow row = data.Rows[index];
                if (row == null || row.IsVanilla) continue;
                string sourceName = SanitizeSourceName(row.SourceDisplayName);
                string tail = row.IsVanilla ? "原版（Vanilla 内置资源）" : (!string.IsNullOrEmpty(row.WorkshopId) ? "工坊 " + SanitizeForInline(row.WorkshopId, 24) : "本地来源");
                StringBuilder line = new StringBuilder();
                if (row.Number == 0)
                {
                    // F.1: loaded but not persisted/numbered yet; never invent @N.
                    line.Append("未编号 [编号未就绪] ");
                }
                else if (corrupt)
                {
                    // M3: still show readable records, but do not print @N selection codes when the
                    // store is damaged/selectors are disabled.
                    line.Append("编号 ").Append(row.Number.ToString(CultureInfo.InvariantCulture)).Append(" [已禁用] ");
                }
                else
                {
                    line.Append("@").Append(row.Number.ToString(CultureInfo.InvariantCulture)).Append(" ");
                }
                if (row.IsCurrentMap) line.Append("★ ");
                line.Append(sourceName).Append(" · ").Append(tail);
                string aliasesText = FormatAliases(row.Aliases);
                if (!string.IsNullOrEmpty(aliasesText)) line.Append(" · 简称: ").Append(aliasesText);
                if (!row.Loaded) line.Append("（未加载；保留编号）");
                blocks.Add(new List<string> { Colorize(line.ToString(), ColorName, rich) });
            }

            return BuildPages(
                headerLines,
                delegate(int page, int total) { return "[无界ID] 本服来源编号（续 " + page.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + " 页）："; },
                blocks,
                string.Empty,
                rich,
                ColorHeader,
                ColorNote);
        }

        private static bool IsNoGiveSeparator(char ch)
        {
            return ch == '；' || ch == ';' || ch == '，' || ch == ',' || ch == '。' || char.IsWhiteSpace(ch);
        }

        /// <summary>
        /// Removes every “本次未发放” occurrence together with adjacent separators (both sides),
        /// collapses redundant separators/whitespace, and trims edges. Callers sanitize first so
        /// zero-width/format-separated phrases are already reassembled.
        /// </summary>
        internal static string StripNoGivePhrase(string value)
        {
            if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
            const string phrase = "本次未发放";
            StringBuilder buffer = new StringBuilder(value);
            int searchIndex = 0;
            while (searchIndex < buffer.Length)
            {
                string current = buffer.ToString();
                int found = current.IndexOf(phrase, searchIndex, StringComparison.Ordinal);
                if (found < 0) break;
                int start = found;
                while (start > 0 && IsNoGiveSeparator(current[start - 1])) start--;
                int end = found + phrase.Length;
                while (end < current.Length && IsNoGiveSeparator(current[end])) end++;
                buffer.Remove(start, end - start);
                searchIndex = Math.Max(0, start - 1);
            }

            StringBuilder collapsed = new StringBuilder();
            bool lastSpace = false;
            bool lastSeparator = false;
            string remaining = buffer.ToString();
            for (int index = 0; index < remaining.Length; index++)
            {
                char ch = remaining[index];
                if (char.IsWhiteSpace(ch))
                {
                    if (collapsed.Length > 0 && !lastSpace && !lastSeparator)
                    {
                        collapsed.Append(' ');
                        lastSpace = true;
                    }
                    continue;
                }
                if (IsNoGiveSeparator(ch))
                {
                    if (collapsed.Length == 0 || lastSeparator) continue;
                    collapsed.Append(ch);
                    lastSeparator = true;
                    lastSpace = false;
                    continue;
                }
                collapsed.Append(ch);
                lastSpace = false;
                lastSeparator = false;
            }
            string result = collapsed.ToString().Trim();
            while (result.Length > 0 && IsNoGiveSeparator(result[result.Length - 1]))
            {
                result = result.Substring(0, result.Length - 1);
            }
            while (result.Length > 0 && IsNoGiveSeparator(result[0]))
            {
                result = result.Substring(1);
            }
            return result.Trim();
        }

        /// <summary>
        /// Cleans an error reason in the mandated order: sanitize without truncation -> strip all
        /// “本次未发放” and adjacent separators -> fallback when empty -> final sanitize+truncate 160.
        /// Sanitizing first ensures phrases split by zero-width/bidi/format chars are reassembled and
        /// then stripped, never left in the header.
        /// </summary>
        internal static string CleanErrorReason(string reason)
        {
            string sanitized = SanitizeForInline(reason ?? "操作失败", int.MaxValue);
            string stripped = StripNoGivePhrase(sanitized);
            if (string.IsNullOrEmpty(stripped) || stripped.Trim().Length == 0) stripped = "操作失败";
            return SanitizeForInline(stripped, 160);
        }

        internal static string RenderErrorFallbackText(string reason)
        {
            return "[无界ID] " + CleanErrorReason(reason) + "；本次未发放。";
        }

        internal static Rc8RenderedMessage RenderError(string reason, Rc8CandidateSet optionalCandidates, bool rich)
        {
            string safeReason = CleanErrorReason(reason);
            Rc8CandidateSet candidateSet = optionalCandidates;
            List<string> headerLines = new List<string>();
            headerLines.Add("[无界ID] " + safeReason);
            bool hasCandidates = candidateSet != null && candidateSet.Count > 0;
            bool storeGate = candidateSet != null && (candidateSet.StoreCorrupted || !candidateSet.StoreHealthy);
            if (storeGate)
            {
                headerLines.Add(StoreWarningText);
            }
            List<List<string>> blocks = hasCandidates ? BuildCandidateBlocks(candidateSet, true, true, false, rich) : new List<List<string>>();
            string footer = "本次未发放。";
            if (hasCandidates && candidateSet.HasCurrentMapStar)
            {
                footer += "★ 表示当前地图来源";
            }
            ushort id = candidateSet == null ? (ushort)0 : candidateSet.Id;
            Rc8RenderedMessage errorMessage = BuildPages(
                headerLines,
                delegate(int page, int total)
                {
                    if (hasCandidates) return "[无界ID] 编号 " + id.ToString(CultureInfo.InvariantCulture) + " 候选（续 " + page.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + " 页）：";
                    return "[无界ID] 续页 " + page.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "：";
                },
                blocks,
                footer,
                rich,
                ColorError,
                ColorNote);
            errorMessage.IsError = true;
            return errorMessage;
        }

        internal static string SanitizeItemName(string value)
        {
            return SanitizeDisplay(value, ItemNameLimit);
        }

        internal static string SanitizeSourceName(string value)
        {
            return SanitizeDisplay(value, SourceNameLimit);
        }

        internal static string SanitizeAlias(string value)
        {
            return SanitizeDisplay(value, AliasLimit);
        }

        internal static string SanitizeForInline(string value, int maxCodePoints)
        {
            return SanitizeDisplay(value, maxCodePoints);
        }

        internal static string SanitizeDisplay(string value, int maxCodePoints)
        {
            if (string.IsNullOrEmpty(value) || maxCodePoints <= 0) return string.Empty;
            StringBuilder builder = new StringBuilder();
            bool lastSpace = false;
            int codePoints = 0;
            for (int index = 0; index < value.Length; index++)
            {
                char ch = value[index];
                bool isPair = false;
                char low = '\0';
                if (char.IsHighSurrogate(ch))
                {
                    if (index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                    {
                        isPair = true;
                        low = value[index + 1];
                    }
                    else
                    {
                        // Finding 5: skip only the lone high-surrogate code unit; never consume the
                        // following normal character.
                        continue;
                    }
                }
                else if (char.IsLowSurrogate(ch))
                {
                    // Lone low surrogate: skip only itself.
                    continue;
                }

                if (isPair)
                {
                    UnicodeCategory pairCategory = CharUnicodeInfo.GetUnicodeCategory(value, index);
                    if (pairCategory == UnicodeCategory.Control || pairCategory == UnicodeCategory.Format
                        || pairCategory == UnicodeCategory.Surrogate || pairCategory == UnicodeCategory.LineSeparator
                        || pairCategory == UnicodeCategory.ParagraphSeparator)
                    {
                        index++;
                        continue;
                    }
                    if (codePoints >= maxCodePoints)
                    {
                        return TruncateCodePoints(builder.ToString(), Math.Max(0, maxCodePoints - 1)) + "…";
                    }
                    builder.Append(ch).Append(low);
                    lastSpace = false;
                    codePoints++;
                    index++;
                    continue;
                }

                if (ch == '<') ch = '\uFF1C';
                else if (ch == '>') ch = '\uFF1E';

                bool explicitRemove = ch == '\u2028' || ch == '\u2029' || ch == '\uFEFF'
                    || (ch >= '\u200B' && ch <= '\u200D') || ch == '\u2060'
                    || (ch >= '\u202A' && ch <= '\u202E') || (ch >= '\u2066' && ch <= '\u2069');
                if (explicitRemove) continue;

                // Finding 5: C1 controls (U+0080..U+009F, including U+0085 NEL) and C0/DEL controls
                // are removed BEFORE char.IsWhiteSpace can fold them to spaces. TAB/LF/CR are the
                // only controls deliberately folded to a space (per G.2).
                if (ch == '\n' || ch == '\r' || ch == '\t')
                {
                    if (builder.Length == 0 || lastSpace) continue;
                    if (codePoints >= maxCodePoints)
                    {
                        return TruncateCodePoints(builder.ToString(), Math.Max(0, maxCodePoints - 1)) + "…";
                    }
                    builder.Append(' ');
                    lastSpace = true;
                    codePoints++;
                    continue;
                }
                if (ch <= '\u001F' || (ch >= '\u007F' && ch <= '\u009F')) continue;

                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (category == UnicodeCategory.Control || category == UnicodeCategory.Format
                    || category == UnicodeCategory.Surrogate || category == UnicodeCategory.LineSeparator
                    || category == UnicodeCategory.ParagraphSeparator)
                {
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (builder.Length == 0 || lastSpace) continue;
                    if (codePoints >= maxCodePoints)
                    {
                        return TruncateCodePoints(builder.ToString(), Math.Max(0, maxCodePoints - 1)) + "…";
                    }
                    builder.Append(' ');
                    lastSpace = true;
                    codePoints++;
                    continue;
                }

                if (codePoints >= maxCodePoints)
                {
                    return TruncateCodePoints(builder.ToString(), Math.Max(0, maxCodePoints - 1)) + "…";
                }
                builder.Append(ch);
                lastSpace = false;
                codePoints++;
            }
            string result = builder.ToString().Trim();
            if (CountCodePoints(result) > maxCodePoints)
            {
                result = TruncateCodePoints(result, Math.Max(0, maxCodePoints - 1)) + "…";
            }
            return result;
        }

        internal static string TruncateCodePoints(string value, int maxCodePoints)
        {
            if (string.IsNullOrEmpty(value) || maxCodePoints <= 0) return string.Empty;
            StringBuilder builder = new StringBuilder();
            int count = 0;
            for (int index = 0; index < value.Length; index++)
            {
                char ch = value[index];
                if (char.IsHighSurrogate(ch))
                {
                    if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) break;
                    if (count + 1 > maxCodePoints) break;
                    builder.Append(ch).Append(value[index + 1]);
                    count++;
                    index++;
                }
                else if (char.IsLowSurrogate(ch))
                {
                    continue;
                }
                else
                {
                    if (count + 1 > maxCodePoints) break;
                    builder.Append(ch);
                    count++;
                }
            }
            return builder.ToString();
        }

        private static int CountCodePoints(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            int count = 0;
            for (int index = 0; index < value.Length; index++)
            {
                char ch = value[index];
                if (char.IsHighSurrogate(ch))
                {
                    if (index + 1 < value.Length && char.IsLowSurrogate(value[index + 1])) index++;
                    count++;
                }
                else if (!char.IsLowSurrogate(ch))
                {
                    count++;
                }
            }
            return count;
        }

        internal static List<List<string>> BuildCandidateBlocks(Rc8CandidateSet set, bool includeCommands, bool includeSelectionCodes, bool suppressStoreSelectors, bool rich)
        {
            Rc8CandidateSet candidateSet = set ?? new Rc8CandidateSet();
            bool suppress = suppressStoreSelectors || candidateSet.StoreCorrupted || !candidateSet.StoreHealthy;
            List<List<string>> blocks = new List<List<string>>();
            for (int index = 0; index < candidateSet.Candidates.Count; index++)
            {
                Rc8CandidateView view = candidateSet.Candidates[index];
                if (view == null) continue;
                List<string> block = new List<string>();
                string nameLine = (view.Star ? "★ " : "  ") + SanitizeItemName(view.DisplayName) + " | " + SanitizeSourceName(view.SourceDisplayName);
                bool showSelection = includeSelectionCodes && !suppress && view.SameSourceMulti
                    && view.SourceNumberAvailable && view.SourceRegistryHealthy && !string.IsNullOrEmpty(view.SelectionCode);
                if (showSelection)
                {
                    nameLine += " [" + view.SelectionCode + "]";
                }
                block.Add(Colorize(nameLine, view.Star ? ColorHeader : ColorName, rich));

                bool showCommand = includeCommands && !suppress && view.IsGiveable && !string.IsNullOrEmpty(view.SelectorCommand);
                if (showCommand)
                {
                    block.Add(Colorize("    " + view.SelectorCommand, ColorCommand, rich));
                }
                else if (!view.IsGiveable && !string.IsNullOrEmpty(view.UnavailableReason))
                {
                    block.Add(Colorize("  原因：" + SanitizeForInline(view.UnavailableReason, 40), ColorNote, rich));
                }
                else if (suppress && view.IsGiveable)
                {
                    block.Add(Colorize("  原因：" + StoreUnavailableReason, ColorNote, rich));
                }
                blocks.Add(block);
            }
            return blocks;
        }

        private static string FormatAliases(List<string> aliases)
        {
            if (aliases == null || aliases.Count == 0) return string.Empty;
            List<string> cleaned = new List<string>();
            for (int index = 0; index < aliases.Count; index++)
            {
                string alias = SanitizeAlias(aliases[index]);
                if (!string.IsNullOrEmpty(alias) && !cleaned.Contains(alias)) cleaned.Add(alias);
            }
            return string.Join(", ", cleaned.ToArray());
        }

        private static Rc8RenderedMessage BuildPages(
            List<string> firstPagePlainHeaderLines,
            Func<int, int, string> continuationHeader,
            List<List<string>> blocks,
            string footerPlain,
            bool rich,
            string headerColor,
            string footerColor)
        {
            Rc8RenderedMessage message = new Rc8RenderedMessage();
            List<List<string>> safeBlocks = blocks ?? new List<List<string>>();
            int attemptPages = 1;
            for (int attempt = 0; attempt < 64; attempt++)
            {
                List<List<string>> pagesLines = PackPages(attemptPages, firstPagePlainHeaderLines, continuationHeader, safeBlocks, footerPlain, rich, headerColor, footerColor);
                int actual = pagesLines.Count;
                if (actual == attemptPages)
                {
                    for (int index = 0; index < pagesLines.Count; index++)
                    {
                        message.Pages.Add(JoinLines(pagesLines[index]));
                    }
                    return message;
                }
                if (actual < 1) actual = 1;
                attemptPages = actual;
            }
            List<List<string>> finalPages = PackPages(attemptPages, firstPagePlainHeaderLines, continuationHeader, safeBlocks, footerPlain, rich, headerColor, footerColor);
            for (int index = 0; index < finalPages.Count; index++)
            {
                string pageText = JoinLines(finalPages[index]);
                if (pageText.Length > MaxPageLength) pageText = TruncateKeepingLines(finalPages[index]);
                message.Pages.Add(pageText);
            }
            return message;
        }

        private static List<List<string>> PackPages(
            int totalPages,
            List<string> firstPagePlainHeaderLines,
            Func<int, int, string> continuationHeader,
            List<List<string>> blocks,
            string footerPlain,
            bool rich,
            string headerColor,
            string footerColor)
        {
            List<List<string>> pages = new List<List<string>>();
            string footerFinal = string.IsNullOrEmpty(footerPlain) ? string.Empty : Colorize(footerPlain, footerColor, rich);
            int footerReserve = footerFinal.Length == 0 ? 0 : footerFinal.Length + 1;
            int pageNumber = 1;
            List<string> pageLines = BuildHeaderLines(1, totalPages, firstPagePlainHeaderLines, continuationHeader, rich, headerColor);
            int initialHeaderCount = pageLines.Count;

            for (int index = 0; index < blocks.Count; index++)
            {
                List<string> block = new List<string>(blocks[index]);
                if (block.Count == 0) continue;
                int extra = (pageLines.Count == 0 ? 0 : 1) + BlockLength(block);
                int currentLength = JoinLines(pageLines).Length;
                if (currentLength + extra + footerReserve <= MaxPageLength)
                {
                    pageLines.AddRange(block);
                    continue;
                }

                bool pageHasBlocks = pageLines.Count > initialHeaderCount;
                if (pageHasBlocks)
                {
                    pages.Add(pageLines);
                    pageNumber++;
                    pageLines = BuildHeaderLines(pageNumber, totalPages, firstPagePlainHeaderLines, continuationHeader, rich, headerColor);
                    initialHeaderCount = pageLines.Count;
                    currentLength = JoinLines(pageLines).Length;
                }

                int capacity = MaxPageLength - JoinLines(pageLines).Length - footerReserve;
                if (pageLines.Count > 0) capacity -= 1;
                if (capacity < 1) capacity = 1;
                if (BlockLength(block) > capacity)
                {
                    block = FitBlock(block, capacity);
                }
                pageLines.AddRange(block);
            }
            pages.Add(pageLines);

            if (!string.IsNullOrEmpty(footerFinal))
            {
                List<string> last = pages[pages.Count - 1];
                last.Add(footerFinal);
                string lastText = JoinLines(last);
                if (lastText.Length > MaxPageLength)
                {
                    // Extreme fallback: shorten non-command content of the final page.
                    pages[pages.Count - 1] = FitPageLines(last, MaxPageLength);
                }
            }
            return pages;
        }

        private static List<string> BuildHeaderLines(
            int page,
            int totalPages,
            List<string> firstPagePlainHeaderLines,
            Func<int, int, string> continuationHeader,
            bool rich,
            string headerColor)
        {
            List<string> lines = new List<string>();
            if (page == 1)
            {
                for (int index = 0; index < firstPagePlainHeaderLines.Count; index++)
                {
                    string plain = firstPagePlainHeaderLines[index];
                    string color = (index == 0) ? headerColor : ColorNote;
                    lines.Add(Colorize(plain, color, rich));
                }
                if (totalPages > 1)
                {
                    lines.Add(Colorize("（第 1/" + totalPages.ToString(CultureInfo.InvariantCulture) + " 页）", ColorNote, rich));
                }
            }
            else
            {
                string plain = continuationHeader == null ? "[无界ID] 续页" : continuationHeader(page, totalPages);
                lines.Add(Colorize(plain, headerColor, rich));
            }
            return lines;
        }

        private static int BlockLength(List<string> block)
        {
            return JoinLines(block).Length;
        }

        private static string JoinLines(List<string> lines)
        {
            return string.Join("\n", lines.ToArray());
        }

        private static string Colorize(string text, string color, bool rich)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            if (!rich) return text;
            return "<color=" + color + ">" + text + "</color>";
        }

        private static List<string> FitBlock(List<string> block, int capacity)
        {
            List<string> fitted = new List<string>(block);
            // Finding 5: shorten non-command lines by code points/surrogate pairs and never split a
            // static color tag or a /give command line.
            for (int iteration = 0; iteration < 8 && BlockLength(fitted) > capacity; iteration++)
            {
                bool changed = false;
                for (int index = 0; index < fitted.Count && BlockLength(fitted) > capacity; index++)
                {
                    string line = fitted[index];
                    if (line.IndexOf("/give ", StringComparison.Ordinal) >= 0) continue;
                    int excess = BlockLength(fitted) - capacity;
                    int keep = Math.Max(0, line.Length - excess);
                    string shortened = TruncateSafe(line, keep);
                    if (!string.Equals(shortened, line, StringComparison.Ordinal))
                    {
                        fitted[index] = shortened;
                        changed = true;
                    }
                }
                if (!changed) break;
            }
            // Last resort: drop non-command lines (never a command line and never a half tag).
            for (int index = fitted.Count - 1; index >= 0 && BlockLength(fitted) > capacity; index--)
            {
                if (fitted[index].IndexOf("/give ", StringComparison.Ordinal) >= 0) continue;
                if (fitted.Count > 1) fitted.RemoveAt(index);
                else fitted[index] = TruncateSafe(fitted[index], Math.Max(0, capacity));
            }
            return fitted;
        }

        private static List<string> FitPageLines(List<string> lines, int maxLength)
        {
            List<string> fitted = new List<string>(lines);
            for (int iteration = 0; iteration < 8 && JoinLines(fitted).Length > maxLength; iteration++)
            {
                bool changed = false;
                for (int index = 0; index < fitted.Count && JoinLines(fitted).Length > maxLength; index++)
                {
                    string line = fitted[index];
                    if (line.IndexOf("/give ", StringComparison.Ordinal) >= 0) continue;
                    int excess = JoinLines(fitted).Length - maxLength;
                    int keep = Math.Max(0, line.Length - excess);
                    string shortened = TruncateSafe(line, keep);
                    if (!string.Equals(shortened, line, StringComparison.Ordinal))
                    {
                        fitted[index] = shortened;
                        changed = true;
                    }
                }
                if (!changed) break;
            }
            for (int index = fitted.Count - 1; index >= 0 && JoinLines(fitted).Length > maxLength && fitted.Count > 1; index--)
            {
                if (fitted[index].IndexOf("/give ", StringComparison.Ordinal) >= 0) continue;
                fitted.RemoveAt(index);
                index = fitted.Count; // re-scan from the end
            }
            if (JoinLines(fitted).Length > maxLength && fitted.Count == 1 && fitted[0].IndexOf("/give ", StringComparison.Ordinal) < 0)
            {
                fitted[0] = TruncateSafe(fitted[0], maxLength);
            }
            return fitted;
        }

        /// <summary>
        /// Truncates a raw or single-static-color-tag line to a UTF-16 budget. Static tags are always
        /// kept balanced and inner text is cut on a code point/surrogate-pair boundary.
        /// </summary>
        private static string TruncateSafe(string line, int maxLength)
        {
            if (line == null) return string.Empty;
            if (line.Length <= maxLength) return line;
            if (maxLength <= 0) return string.Empty;
            const string openPrefix = "<color=#";
            const string closeTag = "</color>";
            if (line.StartsWith(openPrefix, StringComparison.Ordinal))
            {
                int openEnd = line.IndexOf('>', openPrefix.Length);
                if (openEnd > 0)
                {
                    int closeIndex = line.LastIndexOf(closeTag, StringComparison.Ordinal);
                    if (closeIndex > openEnd)
                    {
                        string open = line.Substring(0, openEnd + 1);
                        string inner = line.Substring(openEnd + 1, closeIndex - openEnd - 1);
                        int budget = maxLength - open.Length - closeTag.Length;
                        if (budget <= 0) return string.Empty;
                        string innerCut = TruncateByUtf16LengthSafely(inner, budget);
                        return open + innerCut + closeTag;
                    }
                }
            }
            return TruncateByUtf16LengthSafely(line, maxLength);
        }

        private static string TruncateByUtf16LengthSafely(string value, int maxUtf16Length)
        {
            if (string.IsNullOrEmpty(value) || maxUtf16Length <= 0) return string.Empty;
            StringBuilder builder = new StringBuilder();
            for (int index = 0; index < value.Length; index++)
            {
                char ch = value[index];
                if (char.IsHighSurrogate(ch))
                {
                    if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) continue;
                    if (builder.Length + 2 > maxUtf16Length) break;
                    builder.Append(ch).Append(value[index + 1]);
                    index++;
                }
                else if (char.IsLowSurrogate(ch))
                {
                    continue;
                }
                else
                {
                    if (builder.Length + 1 > maxUtf16Length) break;
                    builder.Append(ch);
                }
            }
            return builder.ToString();
        }

        private static string TruncateToLength(string value, int maxLength)
        {
            return TruncateSafe(value, maxLength);
        }

        private static string TruncateKeepingLines(List<string> lines)
        {
            string text = JoinLines(lines);
            if (text.Length <= MaxPageLength) return text;
            List<string> fitted = new List<string>(lines);
            for (int iteration = 0; iteration < 8 && JoinLines(fitted).Length > MaxPageLength; iteration++)
            {
                bool changed = false;
                for (int index = 0; index < fitted.Count && JoinLines(fitted).Length > MaxPageLength; index++)
                {
                    string line = fitted[index];
                    if (line.IndexOf("/give ", StringComparison.Ordinal) >= 0) continue;
                    int excess = JoinLines(fitted).Length - MaxPageLength;
                    int keep = Math.Max(0, line.Length - excess);
                    string shortened = TruncateSafe(line, keep);
                    if (!string.Equals(shortened, line, StringComparison.Ordinal))
                    {
                        fitted[index] = shortened;
                        changed = true;
                    }
                }
                if (!changed) break;
            }
            for (int index = fitted.Count - 1; index >= 0 && JoinLines(fitted).Length > MaxPageLength && fitted.Count > 1; index--)
            {
                if (fitted[index].IndexOf("/give ", StringComparison.Ordinal) >= 0) continue;
                fitted.RemoveAt(index);
                index = fitted.Count;
            }
            if (JoinLines(fitted).Length > MaxPageLength && fitted.Count == 1 && fitted[0].IndexOf("/give ", StringComparison.Ordinal) < 0)
            {
                fitted[0] = TruncateSafe(fitted[0], MaxPageLength);
            }
            return JoinLines(fitted);
        }
    }
}
