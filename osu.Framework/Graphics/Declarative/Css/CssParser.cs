// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace osu.Framework.Graphics.Declarative.Css
{
    /// <summary>
    /// Resilient parser for Torii's custom-component-aware CSS dialect.
    /// Supports component tag selectors, <c>::part(name)</c>, <c>[attr="value"]</c>,
    /// <c>:hover</c>/<c>:active</c>/<c>:selected</c>/<c>:checked</c>/<c>:expanded</c>/<c>:exiting</c>,
    /// descendant &amp; child combinators, <c>:root</c>, <c>@starting-style</c>, and <c>@keyframes</c>.
    /// </summary>
    public static class CssParser
    {
        public static CssStylesheet Parse(string css, string sourceName = "inline.css")
        {
            var sheet = new CssStylesheet(sourceName);
            string stripped = stripComments(css);
            int order = 0;
            int pos = 0;

            parseTopLevel(stripped, ref pos, stripped.Length, sheet, isStartingStyle: false, ref order);
            return sheet;
        }

        private static void parseTopLevel(string text, ref int pos, int end, CssStylesheet sheet, bool isStartingStyle, ref int order)
        {
            while (pos < end)
            {
                skipWhitespace(text, ref pos, end);
                if (pos >= end) break;

                if (text[pos] == '@')
                {
                    parseAtRule(text, ref pos, end, sheet, ref order);
                    continue;
                }

                int braceOpen = findOutsideParensAndStrings(text, pos, end, '{');
                if (braceOpen < 0) break;

                string selectorGroup = text[pos..braceOpen].Trim();
                int braceClose = findMatchingBrace(text, braceOpen, end);
                if (braceClose < 0)
                {
                    sheet.ParseWarnings.Add($"{sheet.SourceName}: Unclosed '{{' near '{selectorGroup}'");
                    break;
                }

                string body = text[(braceOpen + 1)..braceClose];
                pos = braceClose + 1;

                if (string.IsNullOrWhiteSpace(selectorGroup))
                    continue;

                var rule = new CssRule
                {
                    IsStartingStyle = isStartingStyle,
                    SourceOrder = order++,
                };

                foreach (string rawSel in splitCommaOutsideParens(selectorGroup))
                {
                    string trimmed = rawSel.Trim();
                    if (string.IsNullOrEmpty(trimmed)) continue;

                    var parsed = parseSelector(trimmed);
                    if (parsed.IsValid)
                        rule.Selectors.Add(parsed);
                    else
                        sheet.ParseWarnings.Add($"{sheet.SourceName}: ignored selector '{trimmed}' ({parsed.Error})");
                }

                parseDeclarations(body, rule.Declarations);

                if (rule.Selectors.Count > 0 && rule.Declarations.Count > 0)
                    sheet.Rules.Add(rule);
            }
        }

        private static void parseAtRule(string text, ref int pos, int end, CssStylesheet sheet, ref int order)
        {
            int start = pos;
            int braceOpen = findOutsideParensAndStrings(text, pos, end, '{');
            int semi = findOutsideParensAndStrings(text, pos, end, ';');

            if (semi >= 0 && (braceOpen < 0 || semi < braceOpen))
            {
                // Statement at-rule (e.g. @import) — unsupported, skip safely.
                sheet.ParseWarnings.Add($"{sheet.SourceName}: unsupported at-rule '{text[start..semi].Trim()}' ignored");
                pos = semi + 1;
                return;
            }

            if (braceOpen < 0)
            {
                pos = end;
                return;
            }

            string prelude = text[start..braceOpen].Trim();
            int braceClose = findMatchingBrace(text, braceOpen, end);
            if (braceClose < 0)
            {
                sheet.ParseWarnings.Add($"{sheet.SourceName}: Unclosed at-rule '{prelude}'");
                pos = end;
                return;
            }

            int innerPos = braceOpen + 1;

            if (prelude.Equals("@starting-style", StringComparison.OrdinalIgnoreCase))
            {
                parseTopLevel(text, ref innerPos, braceClose, sheet, isStartingStyle: true, ref order);
            }
            else if (prelude.StartsWith("@keyframes", StringComparison.OrdinalIgnoreCase))
            {
                string name = prelude["@keyframes".Length..].Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    var kf = parseKeyframes(name, text, innerPos, braceClose);
                    sheet.Keyframes[name] = kf;
                }
            }
            else
            {
                sheet.ParseWarnings.Add($"{sheet.SourceName}: unsupported at-rule '{prelude}' ignored");
            }

            pos = braceClose + 1;
        }

        private static CssKeyframes parseKeyframes(string name, string text, int start, int end)
        {
            var kf = new CssKeyframes(name);
            int pos = start;

            while (pos < end)
            {
                skipWhitespace(text, ref pos, end);
                if (pos >= end) break;

                int braceOpen = findOutsideParensAndStrings(text, pos, end, '{');
                if (braceOpen < 0) break;

                string stopHeader = text[pos..braceOpen].Trim();
                int braceClose = findMatchingBrace(text, braceOpen, end);
                if (braceClose < 0) break;

                string body = text[(braceOpen + 1)..braceClose];
                pos = braceClose + 1;

                var decls = new List<CssDeclaration>();
                parseDeclarations(body, decls);

                foreach (string token in stopHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    float progress;
                    if (token.Equals("from", StringComparison.OrdinalIgnoreCase))
                        progress = 0f;
                    else if (token.Equals("to", StringComparison.OrdinalIgnoreCase))
                        progress = 1f;
                    else if (token.EndsWith('%') && float.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
                        progress = Math.Clamp(pct / 100f, 0f, 1f);
                    else
                        continue;

                    var stop = new CssKeyframeStop { Progress = progress };
                    stop.Declarations.AddRange(decls);
                    kf.Stops.Add(stop);
                }
            }

            kf.Stops.Sort((a, b) => a.Progress.CompareTo(b.Progress));
            return kf;
        }

        public static void parseDeclarations(string body, List<CssDeclaration> output)
        {
            foreach (string rawDecl in splitOutsideParens(body, ';'))
            {
                string decl = rawDecl.Trim();
                if (string.IsNullOrEmpty(decl)) continue;

                int colon = decl.IndexOf(':');
                if (colon <= 0) continue;

                string prop = decl[..colon].Trim();
                string val = decl[(colon + 1)..].Trim();
                bool important = false;

                int bang = val.LastIndexOf('!');
                if (bang >= 0 && val[(bang + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase))
                {
                    important = true;
                    val = val[..bang].Trim();
                }

                if (!string.IsNullOrEmpty(prop) && !string.IsNullOrEmpty(val))
                    output.Add(new CssDeclaration(prop.StartsWith("--", StringComparison.Ordinal) ? prop : prop.ToLowerInvariant(), val, important));
            }
        }

        /// <summary>
        /// Parses a selector. Unsupported or malformed syntax produces a selector with <see cref="CssSelector.Error"/> set
        /// (and an empty <see cref="CssSelector.Chain"/>), so it never matches instead of silently matching too much.
        /// </summary>
        public static CssSelector ParseSelector(string raw) => parseSelector(raw);

        public static CssSelector parseSelector(string raw)
        {
            var selector = new CssSelector(raw);

            try
            {
                int i = 0;
                int len = raw.Length;
                var pendingCombinator = CssCombinator.None;
                bool sawWhitespace = false;

                while (i < len)
                {
                    if (char.IsWhiteSpace(raw[i]))
                    {
                        sawWhitespace = true;
                        i++;
                        continue;
                    }

                    char c = raw[i];

                    if (c is '>' or '+' or '~')
                    {
                        if (selector.Chain.Count == 0 || pendingCombinator != CssCombinator.None)
                            throw new FormatException($"unexpected combinator '{c}'");

                        pendingCombinator = c switch
                        {
                            '>' => CssCombinator.Child,
                            '+' => CssCombinator.AdjacentSibling,
                            _ => CssCombinator.GeneralSibling,
                        };
                        i++;
                        sawWhitespace = false;
                        continue;
                    }

                    var simple = parseCompound(raw, ref i, len, allowPart: true);

                    if (selector.Chain.Count == 0)
                        simple.CombinatorFromPrevious = CssCombinator.None;
                    else if (pendingCombinator != CssCombinator.None)
                        simple.CombinatorFromPrevious = pendingCombinator;
                    else if (sawWhitespace)
                        simple.CombinatorFromPrevious = CssCombinator.Descendant;
                    else
                        throw new FormatException("missing combinator");

                    pendingCombinator = CssCombinator.None;
                    sawWhitespace = false;
                    selector.Chain.Add(simple);
                }

                if (pendingCombinator != CssCombinator.None)
                    throw new FormatException("dangling combinator");

                if (selector.Chain.Count == 0)
                    throw new FormatException("empty selector");
            }
            catch (FormatException ex)
            {
                selector.Chain.Clear();
                selector.Error = ex.Message;
            }

            return selector;
        }

        private static CssSimpleSelector parseCompound(string raw, ref int i, int len, bool allowPart)
        {
            var simple = new CssSimpleSelector();
            int start = i;
            bool afterPart = false;

            while (i < len && !char.IsWhiteSpace(raw[i]) && raw[i] is not ('>' or '+' or '~' or ',' or ')'))
            {
                char c = raw[i];

                if (c == '*')
                {
                    if (i != start) throw new FormatException("'*' must start a compound selector");
                    simple.IsUniversal = true;
                    i++;
                }
                else if (c == '.')
                {
                    i++;
                    string cls = readIdent(raw, ref i, len);
                    if (string.IsNullOrEmpty(cls)) throw new FormatException("expected class name after '.'");
                    simple.Classes.Add(cls);
                }
                else if (c == '#')
                {
                    i++;
                    string id = readIdent(raw, ref i, len);
                    if (string.IsNullOrEmpty(id)) throw new FormatException("expected id after '#'");
                    simple.Id = id;
                }
                else if (c == '[')
                {
                    i++;
                    int close = findAttributeClose(raw, i);
                    if (close < 0) throw new FormatException("unclosed '['");

                    simple.Attributes.Add(parseAttributeMatcher(raw[i..close]));
                    i = close + 1;
                }
                else if (c == ':')
                {
                    if (i + 1 < len && raw[i + 1] == ':')
                    {
                        i += 2;
                        string pseudoElem = readIdent(raw, ref i, len);

                        if (!allowPart || !pseudoElem.Equals("part", StringComparison.OrdinalIgnoreCase))
                            throw new FormatException($"unsupported pseudo-element '::{pseudoElem}' (only ::part(name) is supported)");
                        if (afterPart)
                            throw new FormatException("only one ::part(...) is allowed per compound selector");
                        if (i >= len || raw[i] != '(')
                            throw new FormatException("expected '(' after ::part");

                        int close = raw.IndexOf(')', i);
                        if (close < 0) throw new FormatException("unclosed ::part(");

                        string partName = raw[(i + 1)..close].Trim();
                        if (string.IsNullOrEmpty(partName)) throw new FormatException("empty ::part()");

                        simple.PartName = partName;
                        afterPart = true;
                        i = close + 1;
                    }
                    else
                    {
                        i++;
                        string pseudo = readIdent(raw, ref i, len).ToLowerInvariant();

                        if (pseudo == "not")
                        {
                            if (afterPart) throw new FormatException(":not() after ::part() is not supported");
                            if (i >= len || raw[i] != '(') throw new FormatException("expected '(' after :not");

                            int close = findMatchingParen(raw, i);
                            if (close < 0) throw new FormatException("unclosed :not(");

                            foreach (string arg in splitOutsideParens(raw[(i + 1)..close], ','))
                            {
                                string a = arg.Trim();
                                int ai = 0;
                                var neg = parseCompound(a, ref ai, a.Length, allowPart: false);
                                if (ai != a.Length) throw new FormatException(":not() only accepts compound selectors");
                                simple.Negations.Add(neg);
                            }

                            i = close + 1;
                            continue;
                        }

                        if (pseudo is "nth-child" or "nth-last-child")
                        {
                            if (afterPart) throw new FormatException($":{pseudo}() after ::part() is not supported");
                            if (i >= len || raw[i] != '(') throw new FormatException($"expected '(' after :{pseudo}");

                            int close = findMatchingParen(raw, i);
                            if (close < 0) throw new FormatException($"unclosed :{pseudo}(");

                            simple.Nth.Add(parseNth(raw[(i + 1)..close], pseudo == "nth-last-child"));
                            i = close + 1;
                            continue;
                        }

                        if (pseudo == "root")
                        {
                            if (afterPart) throw new FormatException(":root after ::part() is invalid");
                            simple.IsRoot = true;
                            continue;
                        }

                        var structural = pseudo switch
                        {
                            "first-child" => CssStructuralPseudo.FirstChild,
                            "last-child" => CssStructuralPseudo.LastChild,
                            "only-child" => CssStructuralPseudo.OnlyChild,
                            "empty" => CssStructuralPseudo.Empty,
                            _ => CssStructuralPseudo.None,
                        };

                        if (structural != CssStructuralPseudo.None)
                        {
                            if (afterPart) throw new FormatException($":{pseudo} after ::part() is not supported");
                            simple.Structural |= structural;
                            continue;
                        }

                        var state = parsePseudoState(pseudo);
                        if (state == StylePseudoState.None)
                            throw new FormatException($"unsupported pseudo-class ':{pseudo}'");

                        if (afterPart)
                            simple.PartRequiredStates |= state;
                        else
                            simple.RequiredStates |= state;
                    }
                }
                else
                {
                    if (i != start) throw new FormatException($"unexpected '{c}'");

                    string tag = readIdent(raw, ref i, len);
                    if (string.IsNullOrEmpty(tag)) throw new FormatException($"unexpected '{c}'");
                    simple.TagName = tag;
                }
            }

            if (i == start)
                throw new FormatException(i < len ? $"unexpected '{raw[i]}'" : "unexpected end of selector");

            return simple;
        }

        /// <summary>
        /// Parses the argument of <c>:nth-child()</c>: <c>odd</c>, <c>even</c>, <c>3</c>, <c>2n+1</c>, <c>-n+3</c>, ...
        /// </summary>
        private static CssNthConstraint parseNth(string argument, bool fromEnd)
        {
            string s = argument.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

            switch (s)
            {
                case "odd":
                    return new CssNthConstraint(fromEnd, 2, 1);

                case "even":
                    return new CssNthConstraint(fromEnd, 2, 0);
            }

            int n = s.IndexOf('n');

            if (n < 0)
            {
                if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                    throw new FormatException($"invalid nth argument '{argument}'");

                return new CssNthConstraint(fromEnd, 0, index);
            }

            string aPart = s[..n];
            string bPart = s[(n + 1)..];

            int a = aPart switch
            {
                "" or "+" => 1,
                "-" => -1,
                _ => int.TryParse(aPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedA) ? parsedA : throw new FormatException($"invalid nth argument '{argument}'"),
            };

            int b = 0;
            if (bPart.Length > 0 && !int.TryParse(bPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out b))
                throw new FormatException($"invalid nth argument '{argument}'");

            return new CssNthConstraint(fromEnd, a, b);
        }

        private static CssAttributeMatcher parseAttributeMatcher(string inner)
        {
            inner = inner.Trim();
            int eq = inner.IndexOf('=');

            if (eq < 0)
            {
                if (string.IsNullOrEmpty(inner)) throw new FormatException("empty attribute selector");
                return new CssAttributeMatcher(inner, null, CssAttributeOperator.Exists);
            }

            var op = CssAttributeOperator.Equals;
            int nameEnd = eq;

            if (eq > 0)
            {
                op = inner[eq - 1] switch
                {
                    '~' => CssAttributeOperator.Includes,
                    '^' => CssAttributeOperator.Prefix,
                    '$' => CssAttributeOperator.Suffix,
                    '*' => CssAttributeOperator.Substring,
                    '|' => CssAttributeOperator.DashMatch,
                    _ => CssAttributeOperator.Equals,
                };

                if (op != CssAttributeOperator.Equals)
                    nameEnd = eq - 1;
            }

            string name = inner[..nameEnd].Trim();
            string value = inner[(eq + 1)..].Trim();

            // Optional case-sensitivity flag ("i"/"s") after the value is accepted and ignored (matching is case-insensitive).
            if (value.Length > 2 && (value.EndsWith(" i", StringComparison.OrdinalIgnoreCase) || value.EndsWith(" s", StringComparison.OrdinalIgnoreCase)))
                value = value[..^2].TrimEnd();

            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
                value = value[1..^1];

            if (string.IsNullOrEmpty(name)) throw new FormatException("missing attribute name");

            return new CssAttributeMatcher(name, value, op);
        }

        private static int findAttributeClose(string s, int start)
        {
            char quote = '\0';
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                }
                else if (c is '"' or '\'')
                    quote = c;
                else if (c == ']')
                    return i;
            }

            return -1;
        }

        private static int findMatchingParen(string s, int openIdx)
        {
            int depth = 0;
            for (int i = openIdx; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }

            return -1;
        }

        private static StylePseudoState parsePseudoState(string pseudo) => pseudo.ToLowerInvariant() switch
        {
            "hover"        => StylePseudoState.Hover,
            "active"       => StylePseudoState.Active,
            "active-state" => StylePseudoState.Active,
            "focus"        => StylePseudoState.Focus,
            "disabled"     => StylePseudoState.Disabled,
            "selected"     => StylePseudoState.Selected,
            "checked"      => StylePseudoState.Checked,
            "expanded"     => StylePseudoState.Expanded,
            "entering"     => StylePseudoState.Entering,
            "exiting"      => StylePseudoState.Exiting,
            _              => StylePseudoState.None,
        };

        private static string readIdent(string s, ref int i, int len)
        {
            int start = i;
            while (i < len && (char.IsLetterOrDigit(s[i]) || s[i] == '-' || s[i] == '_'))
                i++;
            return s[start..i];
        }

        private static string stripComments(string css)
        {
            var sb = new StringBuilder(css.Length);
            int i = 0;

            while (i < css.Length)
            {
                if (i + 1 < css.Length && css[i] == '/' && css[i + 1] == '*')
                {
                    int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? css.Length : end + 2;
                    continue;
                }

                sb.Append(css[i++]);
            }

            return sb.ToString();
        }

        private static void skipWhitespace(string s, ref int pos, int end)
        {
            while (pos < end && char.IsWhiteSpace(s[pos]))
                pos++;
        }

        private static int findOutsideParensAndStrings(string s, int start, int end, char target)
        {
            int depth = 0;
            bool inSingle = false;
            bool inDouble = false;

            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c == '\'' && !inDouble) inSingle = !inSingle;
                else if (c == '"' && !inSingle) inDouble = !inDouble;
                else if (!inSingle && !inDouble)
                {
                    if (c == '(' || c == '[') depth++;
                    else if (c == ')' || c == ']') depth = Math.Max(0, depth - 1);
                    else if (depth == 0 && c == target) return i;
                }
            }

            return -1;
        }

        private static int findMatchingBrace(string s, int openBrace, int end)
        {
            int depth = 0;
            bool inSingle = false;
            bool inDouble = false;

            for (int i = openBrace; i < end; i++)
            {
                char c = s[i];
                if (c == '\'' && !inDouble) inSingle = !inSingle;
                else if (c == '"' && !inSingle) inDouble = !inDouble;
                else if (!inSingle && !inDouble)
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) return i;
                    }
                }
            }

            return -1;
        }

        private static IEnumerable<string> splitCommaOutsideParens(string s) => splitOutsideParens(s, ',');

        private static IEnumerable<string> splitOutsideParens(string s, char separator)
        {
            int depth = 0;
            bool inSingle = false;
            bool inDouble = false;
            int start = 0;

            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\'' && !inDouble) inSingle = !inSingle;
                else if (c == '"' && !inSingle) inDouble = !inDouble;
                else if (!inSingle && !inDouble)
                {
                    if (c == '(' || c == '[') depth++;
                    else if (c == ')' || c == ']') depth = Math.Max(0, depth - 1);
                    else if (depth == 0 && c == separator)
                    {
                        yield return s[start..i];
                        start = i + 1;
                    }
                }
            }

            if (start <= s.Length)
                yield return s[start..];
        }
    }
}
