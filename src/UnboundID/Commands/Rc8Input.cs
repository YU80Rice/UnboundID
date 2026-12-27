using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnboundID.Commands
{
    internal enum Rc8TargetMode
    {
        Self = 0,
        Explicit = 1
    }

    internal enum Rc8ParseKind
    {
        PassThrough = 0,
        Give = 1,
        IdQuery = 2,
        Error = 3
    }

    internal enum Rc8OwnNumericDecision
    {
        PassThrough = 0,
        OwnUniqueExact = 1,
        ConflictPrompt = 2,
        SilentZero = 3,
        Error = 4
    }

    internal sealed class Rc8ParsedGive
    {
        public ushort ItemId;
        public string RawItemToken;
        public string SourceToken;
        public bool HasSource;
        public int SourceOrdinal;
        public bool HasOrdinal;
        public bool HasQuantity;
        public uint Quantity;
        public string TargetToken;
        public Rc8TargetMode TargetMode;
        public bool HadFullWidth;
        public bool IsBareNumeric;
        // Extra context for runtime glue (blueprint C item 1 / D.2 step 1).
        public string RawTargetToken;
        public bool TargetWasFullWidthFallback;
        public bool RequiresConflictCheck;
        public bool RequiresOwnNumericGive;
    }

    internal sealed class Rc8ParseResult
    {
        public Rc8ParseKind Kind;
        public Rc8ParsedGive Parsed;
        public string RawParameter;
        public string ErrorCode;
        public string ErrorMessage;

        internal static Rc8ParseResult PassThrough(string rawParameter)
        {
            return new Rc8ParseResult { Kind = Rc8ParseKind.PassThrough, RawParameter = rawParameter };
        }

        internal static Rc8ParseResult Error(string rawParameter, string errorCode, string errorMessage)
        {
            return new Rc8ParseResult { Kind = Rc8ParseKind.Error, RawParameter = rawParameter, ErrorCode = errorCode, ErrorMessage = errorMessage };
        }

        internal static Rc8ParseResult Give(string rawParameter, Rc8ParsedGive parsed)
        {
            return new Rc8ParseResult { Kind = Rc8ParseKind.Give, RawParameter = rawParameter, Parsed = parsed };
        }
    }

    /// <summary>
    /// Pure raw-first /give parser (blueprint D.2/D.5/D.6). PassThrough always keeps the original
    /// parameter verbatim for the vanilla CommandGive. Extension parsing is entered only when the
    /// original item base is an ASCII ushort number and the token is a selector or a numeric/quantity
    /// candidate; names, GUIDs, and names containing full-width @, /, or digits remain untouched.
    /// </summary>
    internal static class Rc8Input
    {
        internal const char FullWidthSlash = '\uFF0F';
        internal const char FullWidthAt = '\uFF20';
        internal const char FullWidthDot = '\uFF0E';

        internal static string NormalizeFullWidth(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value ?? string.Empty;
            }

            char[] chars = value.ToCharArray();
            bool changed = false;
            for (int index = 0; index < chars.Length; index++)
            {
                char ch = chars[index];
                if (ch >= '\uFF10' && ch <= '\uFF19')
                {
                    chars[index] = (char)('0' + (ch - '\uFF10'));
                    changed = true;
                }
                else if (ch == FullWidthAt)
                {
                    chars[index] = '@';
                    changed = true;
                }
                else if (ch == FullWidthDot || ch == '\uFF0E')
                {
                    chars[index] = '.';
                    changed = true;
                }
                else if (ch == FullWidthSlash)
                {
                    chars[index] = '/';
                    changed = true;
                }
            }

            return changed ? new string(chars) : value;
        }

        internal static bool IsRawAsciiNumericBase(string rawItemToken)
        {
            string baseToken = ExtractBaseToken(rawItemToken);
            ushort ignored;
            return baseToken.Length > 0 && IsAllAsciiDigits(baseToken) && ushort.TryParse(baseToken, NumberStyles.None, CultureInfo.InvariantCulture, out ignored);
        }

        internal static bool IsDigitOrFullWidthDigit(char ch)
        {
            return (ch >= '0' && ch <= '9') || (ch >= '\uFF10' && ch <= '\uFF19');
        }

        internal static bool ContainsOnlyDigitShaped(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int index = 0; index < text.Length; index++)
            {
                if (!IsDigitOrFullWidthDigit(text[index])) return false;
            }
            return true;
        }

        internal static bool TryParseNormalizedUshort(string token, out ushort value)
        {
            value = 0;
            if (!ContainsOnlyDigitShaped(token)) return false;
            string normalized = NormalizeFullWidth(token);
            return ushort.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        internal static bool IsRawDigitNumericBase(string rawItemToken)
        {
            string baseToken = ExtractBaseToken(rawItemToken);
            ushort ignored;
            return baseToken.Length > 0 && ContainsOnlyDigitShaped(baseToken) && TryParseNormalizedUshort(baseToken, out ignored);
        }

        /// <summary>
        /// Pure RC9 decision table for bare numeric /give handling. Does not touch store, assets or
        /// game objects; callers perform readiness/target/preflight outside. ASCII bare 0/1 stays
        /// PassThrough (vanilla); fullwidth-normalized bare 0 is silent zero; >=2 is a conflict
        /// prompt; unique fullwidth bare is exact-give when target and unique record/asset are
        /// available regardless of store health (source numbers/aliases are not needed).
        /// </summary>
        internal static Rc8OwnNumericDecision DecideOwnNumericGive(
            bool requiresOwnNumericGive,
            int candidateCount,
            bool uniqueCandidateAvailable,
            bool targetAvailable,
            bool storeUnhealthy)
        {
            if (!requiresOwnNumericGive)
            {
                return candidateCount >= 2 ? Rc8OwnNumericDecision.ConflictPrompt : Rc8OwnNumericDecision.PassThrough;
            }
            if (candidateCount <= 0) return Rc8OwnNumericDecision.SilentZero;
            if (candidateCount >= 2) return Rc8OwnNumericDecision.ConflictPrompt;
            if (!targetAvailable || !uniqueCandidateAvailable) return Rc8OwnNumericDecision.Error;
            return Rc8OwnNumericDecision.OwnUniqueExact;
        }

        internal static bool TryNormalizeSelector(string raw, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            int atIndex = IndexOfAt(raw);
            if (atIndex <= 0)
            {
                return false;
            }

            string rawBase = raw.Substring(0, atIndex);
            if (rawBase.Length == 0 || !ContainsOnlyDigitShaped(rawBase))
            {
                return false;
            }

            ushort ignored;
            if (!TryParseNormalizedUshort(rawBase, out ignored))
            {
                return false;
            }

            string candidate = NormalizeFullWidth(raw);
            int normalizedAt = candidate.IndexOf('@');
            if (normalizedAt <= 0)
            {
                return false;
            }

            string basePart = candidate.Substring(0, normalizedAt);
            string selectorPart = candidate.Substring(normalizedAt + 1);
            if (basePart.Length == 0 || !IsAllAsciiDigits(basePart) || selectorPart.Length == 0)
            {
                return false;
            }
            if (ContainsWhitespaceOrControl(selectorPart) || selectorPart.IndexOf('@') >= 0 || selectorPart.IndexOf('/') >= 0)
            {
                return false;
            }

            string sourceToken;
            int ordinal;
            bool hasOrdinal;
            if (!TrySplitSelectorBody(selectorPart, out sourceToken, out hasOrdinal, out ordinal))
            {
                return false;
            }

            // A numeric source token may be a short number or a full workshop id; the store decides
            // whether both match. Here only structural validity is checked.
            normalized = basePart + "@" + sourceToken + (hasOrdinal ? "." + ordinal.ToString(CultureInfo.InvariantCulture) : string.Empty);
            return true;
        }

        internal static bool IsSelectorToken(string token)
        {
            string ignored;
            return TryNormalizeSelector(token, out ignored);
        }

        /// <summary>
        /// Parses a vanilla /give parameter. A null/PassThrough result means the caller must pass the
        /// original parameter to vanilla untouched. Error is only returned for malformed RC8 selectors;
        /// invalid quantities and vanilla-shaped errors stay PassThrough so vanilla reports them.
        /// </summary>
        internal static Rc8ParseResult ParseGive(string parameter, string executorIdText, Func<string, bool> tryResolveTarget)
        {
            if (parameter == null)
            {
                return Rc8ParseResult.PassThrough(string.Empty);
            }

            string[] rawParts = SplitAsciiSlash(parameter);
            if (rawParts.Length < 1 || rawParts.Length > 3)
            {
                return Rc8ParseResult.PassThrough(parameter);
            }

            bool rawTargetResolved = SafeResolve(tryResolveTarget, rawParts[0]);

            // D.5 rule 5: full-width slash may spell a target boundary only when the raw target failed
            // to resolve, the normalized first segment resolves to a player, and the remaining tokens
            // are a legal selector / numeric candidate. The caller still checks conflict for a bare
            // numeric suffix (rawParts remain otherwise untouched).
            if (!rawTargetResolved && rawParts[0].IndexOf(FullWidthSlash) >= 0)
            {
                string[] firstSegments = SplitFullWidthSlash(rawParts[0]);
                if (firstSegments.Length >= 2)
                {
                    string fallbackTargetRaw = firstSegments[0];
                    string fallbackTargetUsed;
                    if (TryResolveTargetToken(tryResolveTarget, fallbackTargetRaw, out fallbackTargetUsed))
                    {
                        List<string> combined = new List<string>();
                        for (int index = 1; index < firstSegments.Length; index++)
                        {
                            if (firstSegments[index].Length > 0)
                            {
                                combined.Add(firstSegments[index]);
                            }
                        }
                        for (int index = 1; index < rawParts.Length; index++)
                        {
                            combined.Add(rawParts[index]);
                        }

                        if (combined.Count == 1 || combined.Count == 2)
                        {
                            string qtyToken = combined.Count == 2 ? combined[1] : null;
                            string rawItemToken = combined[0];
                            Rc8ParseResult fallback = BuildGive(parameter, rawItemToken, qtyToken, Rc8TargetMode.Explicit, fallbackTargetUsed, rawParts[0], true, tryResolveTarget);
                            if (fallback.Kind == Rc8ParseKind.Give)
                            {
                                fallback.Parsed.HadFullWidth = true;
                                fallback.Parsed.TargetWasFullWidthFallback = true;
                                fallback.Parsed.RequiresConflictCheck = fallback.Parsed.IsBareNumeric;
                                fallback.Parsed.RequiresOwnNumericGive = fallback.Parsed.IsBareNumeric && fallback.Parsed.HadFullWidth;
                                return fallback;
                            }
                        }
                    }
                }
            }

            // Original semantics: a single part which resolves as a player has no item argument;
            // keep vanilla's own handling rather than inventing an item.
            if (rawParts.Length == 1 && rawTargetResolved)
            {
                return Rc8ParseResult.PassThrough(parameter);
            }

            Rc8TargetMode targetMode;
            string targetToken;
            string itemToken;
            string qtyTokenRaw;

            if (rawParts.Length >= 2 && rawTargetResolved)
            {
                targetMode = Rc8TargetMode.Explicit;
                targetToken = rawParts[0];
                itemToken = rawParts[1];
                qtyTokenRaw = rawParts.Length == 3 ? rawParts[2] : null;
            }
            else
            {
                targetMode = Rc8TargetMode.Self;
                targetToken = null;
                itemToken = rawParts[0];
                qtyTokenRaw = rawParts.Length >= 2 ? rawParts[1] : null;
            }

            return BuildGive(parameter, itemToken, qtyTokenRaw, targetMode, targetToken, null, false, tryResolveTarget);
        }

        private static Rc8ParseResult BuildGive(
            string rawParameter,
            string itemToken,
            string qtyTokenRaw,
            Rc8TargetMode targetMode,
            string targetToken,
            string rawTargetToken,
            bool fallback,
            Func<string, bool> tryResolveTarget)
        {
            if (itemToken == null || itemToken.Length == 0)
            {
                return Rc8ParseResult.PassThrough(rawParameter);
            }

            // Full-width quantity supplied inside the item token (after a selector or bare numeric):
            // only the selector / bare numeric branches below consume it.
            string qtyToken = qtyTokenRaw;
            bool hadFullWidth = false;
            bool itemHadFullWidthQty = false;

            int atIndex = IndexOfAt(itemToken);
            if (atIndex > 0)
            {
                string rawBase = itemToken.Substring(0, atIndex);
                if (!ContainsOnlyDigitShaped(rawBase))
                {
                    // Names containing @ / full-width @ are never extension syntax.
                    return Rc8ParseResult.PassThrough(rawParameter);
                }

                ushort itemId;
                if (!TryParseNormalizedUshort(rawBase, out itemId))
                {
                    // Digit-shaped base outside ushort stays vanilla's own handling.
                    return Rc8ParseResult.PassThrough(rawParameter);
                }

                string selectorPart = itemToken;
                int slashIndex = itemToken.IndexOf(FullWidthSlash, atIndex);
                if (slashIndex >= 0)
                {
                    if (qtyToken != null)
                    {
                        return Rc8ParseResult.PassThrough(rawParameter);
                    }
                    if (itemToken.IndexOf(FullWidthSlash, slashIndex + 1) >= 0)
                    {
                        return Rc8ParseResult.PassThrough(rawParameter);
                    }
                    selectorPart = itemToken.Substring(0, slashIndex);
                    qtyToken = itemToken.Substring(slashIndex + 1);
                    itemHadFullWidthQty = true;
                    hadFullWidth = true;
                }

                string normalizedSelector;
                if (!TryNormalizeSelector(selectorPart, out normalizedSelector))
                {
                    return Rc8ParseResult.Error(rawParameter, "INVALID_SELECTOR", "来源选择器格式无效");
                }

                int normalizedAt = normalizedSelector.IndexOf('@');
                string selectorBody = normalizedSelector.Substring(normalizedAt + 1);
                string sourceToken;
                bool hasOrdinal;
                int ordinal;
                if (!TrySplitSelectorBody(selectorBody, out sourceToken, out hasOrdinal, out ordinal))
                {
                    return Rc8ParseResult.Error(rawParameter, "INVALID_SELECTOR", "来源选择器格式无效");
                }

                uint quantity;
                bool hasQuantity;
                if (!TryParseQuantity(qtyToken, out quantity, out hasQuantity, out hadFullWidth))
                {
                    // Invalid quantity stays vanilla's own error path (D.2 step 1).
                    return Rc8ParseResult.PassThrough(rawParameter);
                }

                hadFullWidth = hadFullWidth || ContainsFullWidth(selectorPart) || itemHadFullWidthQty;
                Rc8ParsedGive parsed = new Rc8ParsedGive
                {
                    ItemId = itemId,
                    RawItemToken = itemToken,
                    SourceToken = sourceToken,
                    HasSource = true,
                    SourceOrdinal = ordinal,
                    HasOrdinal = hasOrdinal,
                    HasQuantity = hasQuantity,
                    Quantity = quantity,
                    TargetMode = targetMode,
                    TargetToken = targetToken,
                    RawTargetToken = rawTargetToken,
                    HadFullWidth = hadFullWidth,
                    IsBareNumeric = false,
                    RequiresConflictCheck = false,
                    TargetWasFullWidthFallback = fallback
                };
                return Rc8ParseResult.Give(rawParameter, parsed);
            }

            // No @: bare numeric path (including no-@ full-width slash quantities). A token with @ at
            // index zero or a non-ASCII base falls through to PassThrough.
            if (atIndex == 0)
            {
                return Rc8ParseResult.PassThrough(rawParameter);
            }

            string numericItemToken = itemToken;
            int fullWidthSlash = numericItemToken.IndexOf(FullWidthSlash);
            if (fullWidthSlash >= 0)
            {
                if (qtyToken != null)
                {
                    return Rc8ParseResult.PassThrough(rawParameter);
                }
                if (numericItemToken.IndexOf(FullWidthSlash, fullWidthSlash + 1) >= 0)
                {
                    return Rc8ParseResult.PassThrough(rawParameter);
                }
                qtyToken = numericItemToken.Substring(fullWidthSlash + 1);
                numericItemToken = numericItemToken.Substring(0, fullWidthSlash);
                hadFullWidth = true;
            }

            if (numericItemToken.Length == 0 || !ContainsOnlyDigitShaped(numericItemToken))
            {
                return Rc8ParseResult.PassThrough(rawParameter);
            }

            ushort numericId;
            if (!TryParseNormalizedUshort(numericItemToken, out numericId))
            {
                return Rc8ParseResult.PassThrough(rawParameter);
            }

            uint bareQuantity;
            bool bareHasQuantity;
            if (!TryParseQuantity(qtyToken, out bareQuantity, out bareHasQuantity, out hadFullWidth))
            {
                return Rc8ParseResult.PassThrough(rawParameter);
            }

            hadFullWidth = hadFullWidth || ContainsFullWidth(itemToken) || (qtyTokenRaw != null && ContainsFullWidth(qtyTokenRaw));
            Rc8ParsedGive bare = new Rc8ParsedGive
            {
                ItemId = numericId,
                RawItemToken = itemToken,
                SourceToken = null,
                HasSource = false,
                SourceOrdinal = 0,
                HasOrdinal = false,
                HasQuantity = bareHasQuantity,
                Quantity = bareQuantity,
                TargetMode = targetMode,
                TargetToken = targetToken,
                RawTargetToken = rawTargetToken,
                HadFullWidth = hadFullWidth,
                IsBareNumeric = true,
                RequiresConflictCheck = true,
                RequiresOwnNumericGive = hadFullWidth,
                TargetWasFullWidthFallback = fallback
            };
            return Rc8ParseResult.Give(rawParameter, bare);
        }

        private static bool TryParseQuantity(string token, out uint quantity, out bool hasQuantity, out bool hadFullWidth)
        {
            quantity = 1u;
            hasQuantity = token != null;
            hadFullWidth = false;
            if (token == null)
            {
                return true;
            }

            string normalized = NormalizeFullWidth(token);
            hadFullWidth = !string.Equals(normalized, token, StringComparison.Ordinal);
            if (normalized.Length == 0)
            {
                return false;
            }
            if (!IsAllAsciiDigits(normalized))
            {
                return false;
            }
            if (!uint.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out quantity))
            {
                return false;
            }
            return true;
        }

        private static bool TrySplitSelectorBody(string body, out string sourceToken, out bool hasOrdinal, out int ordinal)
        {
            sourceToken = null;
            hasOrdinal = false;
            ordinal = 0;
            if (string.IsNullOrEmpty(body))
            {
                return false;
            }

            int dot = body.LastIndexOf('.');
            if (dot >= 0)
            {
                if (dot == 0 || dot == body.Length - 1)
                {
                    return false;
                }
                string ordinalText = body.Substring(dot + 1);
                if (!IsAllAsciiDigits(ordinalText))
                {
                    return false;
                }
                int parsed;
                if (!int.TryParse(ordinalText, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) || parsed <= 0)
                {
                    return false;
                }
                sourceToken = body.Substring(0, dot);
                hasOrdinal = true;
                ordinal = parsed;
            }
            else
            {
                sourceToken = body;
            }

            if (string.IsNullOrEmpty(sourceToken))
            {
                return false;
            }
            if (sourceToken.IndexOf('.') >= 0 || ContainsWhitespaceOrControl(sourceToken))
            {
                return false;
            }
            return true;
        }

        private static string ExtractBaseToken(string rawItemToken)
        {
            if (string.IsNullOrEmpty(rawItemToken))
            {
                return string.Empty;
            }

            int cut = rawItemToken.Length;
            int atIndex = IndexOfAt(rawItemToken);
            if (atIndex >= 0 && atIndex < cut)
            {
                cut = atIndex;
            }
            if (cut == rawItemToken.Length)
            {
                int slashIndex = rawItemToken.IndexOf(FullWidthSlash);
                if (slashIndex >= 0 && slashIndex < cut)
                {
                    cut = slashIndex;
                }
            }
            return rawItemToken.Substring(0, cut);
        }

        private static int IndexOfAt(string text)
        {
            int ascii = text.IndexOf('@');
            int full = text.IndexOf(FullWidthAt);
            if (ascii < 0) return full;
            if (full < 0) return ascii;
            return Math.Min(ascii, full);
        }

        private static bool ContainsFullWidth(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int index = 0; index < text.Length; index++)
            {
                char ch = text[index];
                if ((ch >= '\uFF10' && ch <= '\uFF19') || ch == FullWidthAt || ch == FullWidthDot || ch == FullWidthSlash)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsWhitespaceOrControl(string text)
        {
            for (int index = 0; index < text.Length; index++)
            {
                char ch = text[index];
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsAllAsciiDigits(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }
            for (int index = 0; index < text.Length; index++)
            {
                char ch = text[index];
                if (ch < '0' || ch > '9')
                {
                    return false;
                }
            }
            return true;
        }

        private static bool SafeResolve(Func<string, bool> tryResolveTarget, string token)
        {
            if (tryResolveTarget == null || string.IsNullOrEmpty(token))
            {
                return false;
            }
            try
            {
                return tryResolveTarget(token);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryResolveTargetToken(Func<string, bool> tryResolveTarget, string rawTargetToken, out string targetUsed)
        {
            targetUsed = null;
            if (SafeResolve(tryResolveTarget, rawTargetToken))
            {
                targetUsed = rawTargetToken;
                return true;
            }

            string normalized = NormalizeFullWidth(rawTargetToken);
            if (!string.Equals(normalized, rawTargetToken, StringComparison.Ordinal) && SafeResolve(tryResolveTarget, normalized))
            {
                targetUsed = normalized;
                return true;
            }
            return false;
        }

        private static string[] SplitAsciiSlash(string serial)
        {
            List<string> parts = new List<string>();
            if (serial == null)
            {
                return parts.ToArray();
            }

            int start = 0;
            while (start < serial.Length)
            {
                int next = serial.IndexOf('/', start);
                if (next == -1)
                {
                    parts.Add(serial.Substring(start));
                    break;
                }
                parts.Add(serial.Substring(start, next - start));
                start = next + 1;
            }
            return parts.ToArray();
        }

        private static string[] SplitFullWidthSlash(string serial)
        {
            List<string> parts = new List<string>();
            if (serial == null)
            {
                return parts.ToArray();
            }

            int start = 0;
            while (start < serial.Length)
            {
                int next = serial.IndexOf(FullWidthSlash, start);
                if (next == -1)
                {
                    parts.Add(serial.Substring(start));
                    break;
                }
                parts.Add(serial.Substring(start, next - start));
                start = next + 1;
            }
            return parts.ToArray();
        }
    }
}
