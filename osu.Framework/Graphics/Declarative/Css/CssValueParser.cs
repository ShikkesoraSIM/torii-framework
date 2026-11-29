// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Effects;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Graphics.Declarative.Css
{
    public readonly record struct CssLengthValue(float Value, bool IsPercent, bool IsAuto)
    {
        public static CssLengthValue Auto => new(0f, false, true);
    }

    /// <summary>
    /// A complete CSS transform. Unspecified functions are identity, so a <c>transform</c> declaration always
    /// replaces the whole transform (as in CSS) rather than only the functions it names.
    /// </summary>
    /// <remarks>
    /// osu.Framework composes scale/shear/rotation around the origin and then translates, regardless of the order
    /// functions are written in.
    /// </remarks>
    public readonly record struct CssTransformValue(
        Vector2 Translate,
        Vector2 TranslatePercent,
        Vector2 Scale,
        float RotationDeg,
        Vector2 Shear)
    {
        public static CssTransformValue Identity => new(Vector2.Zero, Vector2.Zero, Vector2.One, 0f, Vector2.Zero);

        public static CssTransformValue Lerp(CssTransformValue a, CssTransformValue b, float t) => new(
            Vector2.Lerp(a.Translate, b.Translate, t),
            Vector2.Lerp(a.TranslatePercent, b.TranslatePercent, t),
            Vector2.Lerp(a.Scale, b.Scale, t),
            a.RotationDeg + (b.RotationDeg - a.RotationDeg) * t,
            Vector2.Lerp(a.Shear, b.Shear, t));
    }

    public enum CssAnimationDirection
    {
        Normal,
        Reverse,
        Alternate,
        AlternateReverse,
    }

    public readonly record struct CssAnimationSpec(
        string Name,
        double DurationMs,
        Easing Easing,
        double DelayMs,
        double IterationCount,
        CssAnimationDirection Direction,
        bool FillForwards,
        bool FillBackwards);

    /// <summary>
    /// Parses CSS values, <c>var(--token)</c>, <c>calc(...)</c>, colors, gradients, transforms,
    /// shadows, transitions, animations, and <c>-osu-*</c> framework properties.
    /// </summary>
    public static class CssValueParser
    {
        public const float REM_PX = 16f;

        private static readonly string[] default_live_vars = { "--beat-kick", "--cursor-dx", "--cursor-dy", "--kiai" };

        public static bool ContainsLiveEngineVar(string raw) => ContainsVarReference(raw, default_live_vars);

        /// <summary>
        /// Whether <paramref name="raw"/> contains a <c>var(--name)</c> reference to any of <paramref name="names"/>.
        /// </summary>
        public static bool ContainsVarReference(string raw, IEnumerable<string> names)
        {
            if (!raw.Contains("var(", StringComparison.OrdinalIgnoreCase))
                return false;

            foreach (string name in names)
            {
                if (raw.Contains(name, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        #region var() substitution and calc()

        /// <summary>
        /// Recursively substitutes <c>var(--name, fallback)</c> references using <paramref name="lookup"/>.
        /// References to names in <paramref name="preserve"/> (live engine variables) are kept verbatim so they can be
        /// re-resolved every frame. <paramref name="unresolved"/> is set when a reference had neither a value nor a fallback.
        /// </summary>
        public static string SubstituteVariables(string raw, Func<string, string?> lookup, ICollection<string>? preserve, out bool unresolved)
        {
            unresolved = false;
            if (!raw.Contains("var(", StringComparison.OrdinalIgnoreCase))
                return raw;

            var sb = new StringBuilder(raw.Length);
            substituteInto(raw, lookup, preserve, sb, ref unresolved, depth: 0);
            return sb.ToString();
        }

        private static void substituteInto(string raw, Func<string, string?> lookup, ICollection<string>? preserve, StringBuilder sb, ref bool unresolved, int depth)
        {
            if (depth > 16)
            {
                unresolved = true;
                return;
            }

            int pos = 0;

            while (pos < raw.Length)
            {
                int idx = raw.IndexOf("var(", pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    sb.Append(raw, pos, raw.Length - pos);
                    return;
                }

                sb.Append(raw, pos, idx - pos);

                int close = findMatchingParen(raw, idx + 3);
                if (close < 0)
                {
                    sb.Append(raw, idx, raw.Length - idx);
                    unresolved = true;
                    return;
                }

                string inside = raw[(idx + 4)..close];
                int comma = findTopLevelComma(inside);
                string varName = (comma >= 0 ? inside[..comma] : inside).Trim();
                string? fallback = comma >= 0 ? inside[(comma + 1)..].Trim() : null;

                if (preserve != null && preserve.Contains(varName))
                {
                    // Keep live references (their fallbacks are resolved now so they don't need lookups later).
                    sb.Append("var(").Append(varName);
                    if (fallback != null)
                    {
                        sb.Append(", ");
                        substituteInto(fallback, lookup, preserve, sb, ref unresolved, depth + 1);
                    }

                    sb.Append(')');
                }
                else
                {
                    string? value = lookup(varName);

                    if (value != null)
                        substituteInto(value, lookup, preserve, sb, ref unresolved, depth + 1);
                    else if (fallback != null)
                        substituteInto(fallback, lookup, preserve, sb, ref unresolved, depth + 1);
                    else
                        unresolved = true;
                }

                pos = close + 1;
            }
        }

        /// <summary>
        /// Expands <c>var(--name, fallback)</c> references and evaluates any <c>calc(...)</c> expressions.
        /// </summary>
        public static string ResolveVariablesAndCalc(string raw, IReadOnlyDictionary<string, string> vars, IReadOnlyDictionary<string, string>? liveVars = null)
        {
            string substituted = SubstituteVariables(raw, name =>
            {
                if (liveVars != null && liveVars.TryGetValue(name, out string? live))
                    return live;

                return vars.TryGetValue(name, out string? v) ? v : null;
            }, null, out _);

            return EvaluateMathFunctions(substituted).Trim();
        }

        /// <summary>
        /// Replaces every <c>calc()</c>, <c>min()</c>, <c>max()</c> and <c>clamp()</c> call with its computed value.
        /// Calls that cannot be evaluated (e.g. mixing <c>%</c> and <c>px</c>, which osu.Framework cannot express) are left as-is,
        /// which makes the declaration fail to parse rather than silently producing a wrong value.
        /// </summary>
        public static string EvaluateMathFunctions(string raw)
        {
            if (raw.IndexOf('(') < 0)
                return raw;

            string current = raw;

            for (int guard = 0; guard < 64; guard++)
            {
                int idx = findMathFunctionStart(current, out int nameLength);
                if (idx < 0)
                    break;

                int close = findMatchingParen(current, idx + nameLength);
                if (close < 0)
                    break;

                string expr = current[idx..(close + 1)];
                if (!TryEvaluateCalc(expr, out float result, out string unit))
                    break;

                current = string.Concat(current.AsSpan(0, idx), formatNumber(result) + unit, current.AsSpan(close + 1));
            }

            return current;
        }

        private static int findMathFunctionStart(string s, out int nameLength)
        {
            // Outermost-first is fine: the evaluator handles nested math functions itself.
            nameLength = 0;
            int best = -1;

            foreach (string fn in new[] { "calc(", "min(", "max(", "clamp(" })
            {
                int i = s.IndexOf(fn, StringComparison.OrdinalIgnoreCase);
                while (i > 0 && (char.IsLetterOrDigit(s[i - 1]) || s[i - 1] == '-'))
                    i = s.IndexOf(fn, i + 1, StringComparison.OrdinalIgnoreCase);

                if (i >= 0 && (best < 0 || i < best))
                {
                    best = i;
                    nameLength = fn.Length - 1;
                }
            }

            return best;
        }

        private static string formatNumber(float v) => v.ToString("0.####", CultureInfo.InvariantCulture);

        public static bool TryEvaluateCalc(string expr, out float result, out string unit)
        {
            int pos = 0;
            try
            {
                var value = parseAddSub(expr, ref pos);
                skipWs(expr, ref pos);
                if (pos != expr.Length)
                    throw new FormatException("trailing characters");

                result = value.Number;
                unit = value.Unit;
                return !float.IsNaN(result) && !float.IsInfinity(result);
            }
            catch (FormatException)
            {
                result = 0f;
                unit = string.Empty;
                return false;
            }
        }

        private readonly record struct CalcValue(float Number, string Unit);

        private static string combineUnitsAdditive(string a, string b)
        {
            if (a.Length == 0) return b;
            if (b.Length == 0) return a;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return a;

            throw new FormatException($"cannot mix '{a}' and '{b}'");
        }

        private static CalcValue parseAddSub(string s, ref int pos)
        {
            var left = parseMulDiv(s, ref pos);
            while (true)
            {
                skipWs(s, ref pos);
                if (pos >= s.Length) break;

                char op = s[pos];
                if (op != '+' && op != '-') break;

                pos++;
                var right = parseMulDiv(s, ref pos);
                string unit = combineUnitsAdditive(left.Unit, right.Unit);
                left = new CalcValue(op == '+' ? left.Number + right.Number : left.Number - right.Number, unit);
            }

            return left;
        }

        private static CalcValue parseMulDiv(string s, ref int pos)
        {
            var left = parseUnary(s, ref pos);
            while (true)
            {
                skipWs(s, ref pos);
                if (pos >= s.Length) break;

                char op = s[pos];
                if (op != '*' && op != '/') break;

                pos++;
                var right = parseUnary(s, ref pos);

                if (op == '*')
                {
                    if (left.Unit.Length > 0 && right.Unit.Length > 0)
                        throw new FormatException("cannot multiply two dimensions");

                    left = new CalcValue(left.Number * right.Number, left.Unit.Length > 0 ? left.Unit : right.Unit);
                }
                else
                {
                    if (right.Unit.Length > 0)
                        throw new FormatException("cannot divide by a dimension");

                    left = new CalcValue(MathF.Abs(right.Number) > 1e-9f ? left.Number / right.Number : 0f, left.Unit);
                }
            }

            return left;
        }

        private static CalcValue parseUnary(string s, ref int pos)
        {
            skipWs(s, ref pos);
            if (pos >= s.Length)
                throw new FormatException("unexpected end of expression");

            if (s[pos] == '-')
            {
                pos++;
                var v = parseUnary(s, ref pos);
                return v with { Number = -v.Number };
            }

            if (s[pos] == '+')
            {
                pos++;
                return parseUnary(s, ref pos);
            }

            if (s[pos] == '(')
            {
                pos++;
                var val = parseAddSub(s, ref pos);
                skipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != ')') throw new FormatException("expected ')'");
                pos++;
                return val;
            }

            if (char.IsLetter(s[pos]))
            {
                int nameStart = pos;
                while (pos < s.Length && char.IsLetter(s[pos]))
                    pos++;

                string fn = s[nameStart..pos].ToLowerInvariant();
                skipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != '(') throw new FormatException($"unexpected identifier '{fn}'");
                pos++;

                var args = new List<CalcValue>();
                while (true)
                {
                    args.Add(parseAddSub(s, ref pos));
                    skipWs(s, ref pos);
                    if (pos < s.Length && s[pos] == ',')
                    {
                        pos++;
                        continue;
                    }

                    if (pos < s.Length && s[pos] == ')')
                    {
                        pos++;
                        break;
                    }

                    throw new FormatException("expected ',' or ')'");
                }

                string unit = string.Empty;
                foreach (var a in args)
                    unit = combineUnitsAdditive(unit, a.Unit);

                switch (fn)
                {
                    case "calc" when args.Count == 1:
                        return args[0] with { Unit = unit };

                    case "min" when args.Count >= 1:
                    {
                        float m = args[0].Number;
                        foreach (var a in args) m = MathF.Min(m, a.Number);
                        return new CalcValue(m, unit);
                    }

                    case "max" when args.Count >= 1:
                    {
                        float m = args[0].Number;
                        foreach (var a in args) m = MathF.Max(m, a.Number);
                        return new CalcValue(m, unit);
                    }

                    case "clamp" when args.Count == 3:
                        return new CalcValue(Math.Clamp(args[1].Number, args[0].Number, MathF.Max(args[0].Number, args[2].Number)), unit);

                    default:
                        throw new FormatException($"unsupported function '{fn}'");
                }
            }

            int start = pos;
            while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] == '.'))
                pos++;

            // Exponent notation (e.g. 1e-3) as produced by some float formatting
            if (pos < s.Length && pos > start && (s[pos] == 'e' || s[pos] == 'E') && pos + 1 < s.Length
                && (char.IsDigit(s[pos + 1]) || ((s[pos + 1] == '-' || s[pos + 1] == '+') && pos + 2 < s.Length && char.IsDigit(s[pos + 2]))))
            {
                pos += 2;
                while (pos < s.Length && char.IsDigit(s[pos]))
                    pos++;
            }

            if (pos == start)
                throw new FormatException($"expected number at {pos}");

            float number = float.Parse(s[start..pos], NumberStyles.Float, CultureInfo.InvariantCulture);

            int unitStart = pos;
            while (pos < s.Length && (char.IsLetter(s[pos]) || s[pos] == '%'))
                pos++;

            string u = s[unitStart..pos].ToLowerInvariant();

            // Normalise units so additive combinations work across equivalent units.
            switch (u)
            {
                case "s":
                    return new CalcValue(number * 1000f, "ms");

                case "rem":
                case "em":
                    return new CalcValue(number * REM_PX, "px");

                case "rad":
                    return new CalcValue(number * 180f / MathF.PI, "deg");

                case "turn":
                    return new CalcValue(number * 360f, "deg");

                case "grad":
                    return new CalcValue(number * 0.9f, "deg");

                default:
                    return new CalcValue(number, u);
            }
        }

        #endregion

        #region Numbers, lengths, angles, times

        private static bool tryParseNumber(string s, out float value)
            => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        public static bool TryParseLength(string raw, out CssLengthValue length)
        {
            string s = raw.Trim();
            if (s.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                length = CssLengthValue.Auto;
                return true;
            }

            if (s.EndsWith('%') && tryParseNumber(s[..^1], out float pct))
            {
                length = new CssLengthValue(pct / 100f, IsPercent: true, IsAuto: false);
                return true;
            }

            if (TryParsePixels(s, out float px))
            {
                length = new CssLengthValue(px, IsPercent: false, IsAuto: false);
                return true;
            }

            length = default;
            return false;
        }

        /// <summary>
        /// Parses an absolute length (<c>px</c>, <c>em</c>/<c>rem</c> as 16px, or unitless) into pixels.
        /// </summary>
        public static bool TryParsePixels(string raw, out float px)
        {
            string s = raw.Trim();

            if (s.EndsWith("rem", StringComparison.OrdinalIgnoreCase) && tryParseNumber(s[..^3], out float rem))
            {
                px = rem * REM_PX;
                return true;
            }

            if (s.EndsWith("em", StringComparison.OrdinalIgnoreCase) && tryParseNumber(s[..^2], out float em))
            {
                px = em * REM_PX;
                return true;
            }

            if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase))
                s = s[..^2];

            return tryParseNumber(s, out px);
        }

        /// <summary>
        /// Lenient numeric parse: strips <c>px</c>/<c>ms</c>/<c>deg</c> suffixes, converts percentages to fractions.
        /// </summary>
        public static float ParseFloat(string raw, float fallback = 0f)
            => TryParseFloat(raw, out float v) ? v : fallback;

        public static bool TryParseFloat(string raw, out float value)
        {
            string s = raw.Trim();

            if (s.EndsWith('%'))
            {
                if (tryParseNumber(s[..^1], out float p))
                {
                    value = p / 100f;
                    return true;
                }

                value = 0;
                return false;
            }

            if (s.EndsWith("deg", StringComparison.OrdinalIgnoreCase) || s.EndsWith("rad", StringComparison.OrdinalIgnoreCase)
                                                                     || s.EndsWith("turn", StringComparison.OrdinalIgnoreCase))
                return TryParseAngleDeg(s, out value);

            if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
                return tryParseNumber(s[..^2], out value);

            return TryParsePixels(s, out value);
        }

        public static bool TryParseAngleDeg(string raw, out float degrees)
        {
            string s = raw.Trim().ToLowerInvariant();

            if (s.EndsWith("deg") && tryParseNumber(s[..^3], out degrees))
                return true;

            if (s.EndsWith("grad") && tryParseNumber(s[..^4], out float grad))
            {
                degrees = grad * 0.9f;
                return true;
            }

            if (s.EndsWith("rad") && tryParseNumber(s[..^3], out float rad))
            {
                degrees = rad * 180f / MathF.PI;
                return true;
            }

            if (s.EndsWith("turn") && tryParseNumber(s[..^4], out float turn))
            {
                degrees = turn * 360f;
                return true;
            }

            return tryParseNumber(s, out degrees);
        }

        public static bool TryParseTimeMs(string raw, out double ms)
        {
            string s = raw.Trim();
            if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
                return double.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out ms);

            if (s.EndsWith('s') || s.EndsWith('S'))
            {
                if (double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                {
                    ms = sec * 1000.0;
                    return true;
                }

                ms = 0;
                return false;
            }

            ms = 0;
            return false;
        }

        public static double ParseTimeMs(string raw, double fallback = 0)
        {
            if (TryParseTimeMs(raw, out double ms))
                return ms;

            return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double num) ? num : fallback;
        }

        public static MarginPadding ParseMarginPadding(string raw)
        {
            var parts = splitSpaceOutsideParens(raw);
            float p(int i) => TryParsePixels(parts[i], out float v) ? v : 0f;

            return parts.Count switch
            {
                1 => new MarginPadding(p(0)),
                2 => new MarginPadding { Vertical = p(0), Horizontal = p(1) },
                3 => new MarginPadding { Top = p(0), Horizontal = p(1), Bottom = p(2) },
                >= 4 => new MarginPadding { Top = p(0), Right = p(1), Bottom = p(2), Left = p(3) },
                _ => default,
            };
        }

        public static Vector2 ParseGap(string raw)
        {
            // CSS `gap: <row-gap> <column-gap>` maps to osu.Framework Spacing (X = column gap, Y = row gap).
            var parts = splitSpaceOutsideParens(raw);
            if (parts.Count == 1)
            {
                float v = TryParsePixels(parts[0], out float g) ? g : 0f;
                return new Vector2(v, v);
            }

            if (parts.Count >= 2)
            {
                float row = TryParsePixels(parts[0], out float r) ? r : 0f;
                float col = TryParsePixels(parts[1], out float c) ? c : 0f;
                return new Vector2(col, row);
            }

            return Vector2.Zero;
        }

        #endregion

        #region Colours

        public static bool TryParseColourInfo(string raw, out ColourInfo colourInfo)
        {
            string s = raw.Trim();

            if (s.StartsWith("linear-gradient(", StringComparison.OrdinalIgnoreCase) && s.EndsWith(')'))
                return tryParseLinearGradient(s["linear-gradient(".Length..^1], out colourInfo);

            if (TryParseColor4(s, out var solid))
            {
                colourInfo = solid;
                return true;
            }

            colourInfo = Color4.White;
            return false;
        }

        private static bool tryParseLinearGradient(string inner, out ColourInfo colourInfo)
        {
            colourInfo = Color4.White;

            var args = splitTopLevelCommas(inner);
            if (args.Count < 2)
                return false;

            // CSS default direction is "to bottom" (180deg).
            float angle = 180f;
            int colorStart = 0;

            string first = args[0].Trim().ToLowerInvariant();
            if (first.StartsWith("to ", StringComparison.Ordinal))
            {
                bool top = first.Contains("top"), bottom = first.Contains("bottom"), left = first.Contains("left"), right = first.Contains("right");
                float dx = right ? 1 : left ? -1 : 0;
                float dy = bottom ? 1 : top ? -1 : 0;
                if (dx == 0 && dy == 0) return false;

                // Convert a direction vector (screen space, +y down) to a CSS angle (0deg = up, clockwise).
                angle = MathF.Atan2(dx, -dy) * 180f / MathF.PI;
                colorStart = 1;
            }
            else if (TryParseAngleDeg(first, out float deg) && !TryParseColor4(first, out _))
            {
                angle = deg;
                colorStart = 1;
            }

            var stops = new List<Color4>();
            for (int i = colorStart; i < args.Count; i++)
            {
                // Stops may carry positions ("#fff 20%"); positions are ignored because osu.Framework colours only have four corners.
                var tokens = splitSpaceOutsideParens(args[i]);
                if (tokens.Count == 0 || !TryParseColor4(tokens[0], out var c))
                    return false;

                stops.Add(c);
            }

            if (stops.Count < 2)
                return false;

            Color4 start = stops[0];
            Color4 end = stops[^1];

            // Project each corner onto the gradient direction to get its interpolation factor.
            float rad = angle * MathF.PI / 180f;
            var dir = new Vector2(MathF.Sin(rad), -MathF.Cos(rad));

            float factor(Vector2 corner)
            {
                // corners in [-0.5, 0.5]^2; gradient line length chosen so the extreme corners hit 0 and 1.
                float extent = (MathF.Abs(dir.X) + MathF.Abs(dir.Y)) * 0.5f;
                if (extent < 1e-6f) return 0.5f;

                return Math.Clamp(Vector2.Dot(corner, dir) / (2 * extent) + 0.5f, 0f, 1f);
            }

            Color4 at(Vector2 corner) => lerpColour(start, end, factor(corner));

            colourInfo = new ColourInfo
            {
                TopLeft = at(new Vector2(-0.5f, -0.5f)),
                TopRight = at(new Vector2(0.5f, -0.5f)),
                BottomLeft = at(new Vector2(-0.5f, 0.5f)),
                BottomRight = at(new Vector2(0.5f, 0.5f)),
            };
            return true;
        }

        private static Color4 lerpColour(Color4 a, Color4 b, float t)
            => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, a.A + (b.A - a.A) * t);

        public static bool TryParseColor4(string raw, out Color4 colour)
        {
            string s = raw.Trim();
            colour = Color4.White;

            if (s.Length == 0)
                return false;

            if (s.Equals("transparent", StringComparison.OrdinalIgnoreCase))
            {
                colour = new Color4(0f, 0f, 0f, 0f);
                return true;
            }

            if (s[0] == '#')
            {
                string hex = s[1..];
                if (hex.Length is not (3 or 4 or 6 or 8))
                    return false;

                foreach (char ch in hex)
                {
                    if (!Uri.IsHexDigit(ch))
                        return false;
                }

                if (hex.Length == 3)
                    hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
                else if (hex.Length == 4)
                    hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}{hex[3]}{hex[3]}";

                colour = Color4Extensions.FromHex(hex);
                return true;
            }

            int paren = s.IndexOf('(');
            if (paren > 0 && s.EndsWith(')'))
            {
                string fn = s[..paren].Trim().ToLowerInvariant();
                var parts = splitColourArgs(s[(paren + 1)..^1]);

                if ((fn == "rgb" || fn == "rgba") && parts.Count is 3 or 4)
                {
                    if (!tryParseRgbChannel(parts[0], out float r) || !tryParseRgbChannel(parts[1], out float g) || !tryParseRgbChannel(parts[2], out float b))
                        return false;

                    float a = 1f;
                    if (parts.Count == 4 && !tryParseAlpha(parts[3], out a))
                        return false;

                    colour = new Color4(r, g, b, a);
                    return true;
                }

                if ((fn == "hsl" || fn == "hsla") && parts.Count is 3 or 4)
                {
                    if (!TryParseAngleDeg(parts[0], out float h) || !TryParseFloat(parts[1], out float sat) || !TryParseFloat(parts[2], out float light))
                        return false;

                    float a = 1f;
                    if (parts.Count == 4 && !tryParseAlpha(parts[3], out a))
                        return false;

                    h = ((h % 360f) + 360f) % 360f / 360f;
                    colour = Colour4.FromHSL(h, Math.Clamp(sat, 0f, 1f), Math.Clamp(light, 0f, 1f)).Opacity(a);
                    return true;
                }

                return false;
            }

            // CSS named colours (all 148 web colours are known to System.Drawing).
            if (char.IsLetter(s[0]))
            {
                var named = System.Drawing.Color.FromName(s);
                if (named.IsKnownColor && !named.IsSystemColor)
                {
                    colour = new Color4(named.R, named.G, named.B, named.A);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Splits colour function arguments in either legacy (<c>r, g, b, a</c>) or modern (<c>r g b / a</c>) syntax.
        /// </summary>
        private static List<string> splitColourArgs(string inner)
        {
            if (inner.Contains(','))
                return splitTopLevelCommas(inner);

            var result = new List<string>();
            int slash = inner.IndexOf('/');
            string main = slash >= 0 ? inner[..slash] : inner;

            result.AddRange(splitSpaceOutsideParens(main));
            if (slash >= 0)
                result.Add(inner[(slash + 1)..].Trim());

            return result;
        }

        private static bool tryParseRgbChannel(string raw, out float value)
        {
            string s = raw.Trim();
            if (s.EndsWith('%'))
            {
                bool ok = tryParseNumber(s[..^1], out float pct);
                value = Math.Clamp(pct / 100f, 0f, 1f);
                return ok;
            }

            bool parsed = tryParseNumber(s, out float v);
            value = Math.Clamp(v / 255f, 0f, 1f);
            return parsed;
        }

        private static bool tryParseAlpha(string raw, out float alpha)
        {
            bool ok = TryParseFloat(raw, out alpha);
            alpha = Math.Clamp(alpha, 0f, 1f);
            return ok;
        }

        #endregion

        #region Borders, shadows, filters

        /// <summary>
        /// Parses <c>border: &lt;width&gt; [style] &lt;color&gt;</c> in any order.
        /// </summary>
        public static bool TryParseBorder(string raw, out float thickness, out Color4 colour)
        {
            thickness = 0f;
            colour = Color4.Transparent;

            string s = raw.Trim();
            if (s.Equals("none", StringComparison.OrdinalIgnoreCase) || s == "0")
                return true;

            bool hasWidth = false, hasColour = false;

            foreach (string token in splitSpaceOutsideParens(s))
            {
                string t = token.ToLowerInvariant();

                if (t is "none" or "hidden")
                {
                    thickness = 0;
                    hasWidth = true;
                    continue;
                }

                if (t is "solid" or "dashed" or "dotted" or "double" or "groove" or "ridge" or "inset" or "outset")
                    continue; // osu.Framework only renders solid borders.

                if (!hasWidth && TryParsePixels(t, out float w))
                {
                    thickness = MathF.Max(0f, w);
                    hasWidth = true;
                    continue;
                }

                if (t is "thin" or "medium" or "thick")
                {
                    thickness = t == "thin" ? 1 : t == "medium" ? 3 : 5;
                    hasWidth = true;
                    continue;
                }

                if (!hasColour && TryParseColor4(token, out colour))
                {
                    hasColour = true;
                    continue;
                }

                return false;
            }

            if (!hasColour)
                colour = Color4.White;

            return hasWidth;
        }

        /// <summary>
        /// Parses the first shadow of a <c>box-shadow</c> list (<c>offset-x offset-y [blur [spread]] [color]</c>).
        /// <c>inset</c> shadows are not supported by osu.Framework edge effects and fail to parse.
        /// </summary>
        public static bool TryParseBoxShadow(string raw, out EdgeEffectParameters shadow)
        {
            shadow = default;
            string s = raw.Trim();

            if (s.Equals("none", StringComparison.OrdinalIgnoreCase))
                return true;

            var shadows = splitTopLevelCommas(s);
            if (shadows.Count == 0)
                return false;

            var lengths = new List<float>();
            Color4 col = Color4.Black.Opacity(0.4f);

            foreach (string token in splitSpaceOutsideParens(shadows[0]))
            {
                if (token.Equals("inset", StringComparison.OrdinalIgnoreCase))
                    return false;

                if (TryParsePixels(token, out float len))
                    lengths.Add(len);
                else if (TryParseColor4(token, out var parsedCol))
                    col = parsedCol;
                else
                    return false;
            }

            if (lengths.Count < 2)
                return false;

            float blur = lengths.Count >= 3 ? MathF.Max(0f, lengths[2]) : 0f;
            float spread = lengths.Count >= 4 ? lengths[3] : 0f;

            shadow = new EdgeEffectParameters
            {
                Type = EdgeEffectType.Shadow,
                Offset = new Vector2(lengths[0], lengths[1]),
                Radius = MathF.Max(0f, blur + spread),
                Colour = col,
            };
            return true;
        }

        public static float ParseBackdropBlur(string raw)
        {
            string s = raw.Trim();
            if (s.Equals("none", StringComparison.OrdinalIgnoreCase))
                return 0f;

            int idx = s.IndexOf("blur(", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return 0f;

            int close = s.IndexOf(')', idx + 5);
            if (close < 0) return 0f;

            return MathF.Max(0f, ParseFloat(s[(idx + 5)..close]));
        }

        #endregion

        #region Transforms

        public static CssTransformValue ParseTransform(string raw)
            => TryParseTransform(raw, out var v, out _) ? v : CssTransformValue.Identity;

        public static bool TryParseTransform(string raw, out CssTransformValue value, out string? error)
        {
            string s = raw.Trim();
            value = CssTransformValue.Identity;
            error = null;

            if (s.Equals("none", StringComparison.OrdinalIgnoreCase))
                return true;

            Vector2 translate = Vector2.Zero;
            Vector2 translatePct = Vector2.Zero;
            Vector2 scale = Vector2.One;
            float rot = 0f;
            Vector2 shear = Vector2.Zero;

            int i = 0;
            while (i < s.Length)
            {
                skipWs(s, ref i);
                if (i >= s.Length) break;

                int paren = s.IndexOf('(', i);
                if (paren < 0)
                {
                    error = $"unexpected '{s[i..]}'";
                    return false;
                }

                string fn = s[i..paren].Trim().ToLowerInvariant();
                int close = findMatchingParen(s, paren);
                if (close < 0)
                {
                    error = $"unclosed {fn}(";
                    return false;
                }

                var args = splitTopLevelCommas(s[(paren + 1)..close]);
                if (args.Count == 1 && fn is "translate" or "scale" or "skew")
                {
                    // Allow space-separated arguments too (as in the individual `translate`/`scale` properties).
                    var spaced = splitSpaceOutsideParens(args[0]);
                    if (spaced.Count > 1) args = spaced;
                }

                i = close + 1;

                bool ok = true;

                switch (fn)
                {
                    case "translate":
                        ok = args.Count >= 1 && addTranslate(args[0], ref translate.X, ref translatePct.X)
                                             && (args.Count < 2 || addTranslate(args[1], ref translate.Y, ref translatePct.Y));
                        break;

                    case "translatex":
                        ok = args.Count == 1 && addTranslate(args[0], ref translate.X, ref translatePct.X);
                        break;

                    case "translatey":
                        ok = args.Count == 1 && addTranslate(args[0], ref translate.Y, ref translatePct.Y);
                        break;

                    case "scale":
                    {
                        if (args.Count is 1 or 2 && TryParseFloat(args[0], out float sx))
                        {
                            float sy = sx;
                            if (args.Count == 2 && !TryParseFloat(args[1], out sy))
                                ok = false;
                            scale *= new Vector2(sx, sy);
                        }
                        else ok = false;

                        break;
                    }

                    case "scalex":
                    {
                        ok = args.Count == 1 && TryParseFloat(args[0], out float v);
                        if (ok) scale.X *= ParseFloat(args[0], 1f);
                        break;
                    }

                    case "scaley":
                    {
                        ok = args.Count == 1 && TryParseFloat(args[0], out float v);
                        if (ok) scale.Y *= ParseFloat(args[0], 1f);
                        break;
                    }

                    case "rotate":
                    case "rotatez":
                    {
                        float deg = 0;
                        ok = args.Count == 1 && TryParseAngleDeg(args[0], out deg);
                        rot += deg;
                        break;
                    }

                    case "skew":
                    {
                        // osu.Framework shear factor = tan(angle)
                        float ax = 0, ay = 0;
                        ok = args.Count is 1 or 2 && TryParseAngleDeg(args[0], out ax) && (args.Count == 1 || TryParseAngleDeg(args[1], out ay));
                        if (ok)
                        {
                            shear.X += MathF.Tan(ax * MathF.PI / 180f);
                            shear.Y += MathF.Tan(ay * MathF.PI / 180f);
                        }

                        break;
                    }

                    case "skewx":
                    {
                        float deg = 0;
                        ok = args.Count == 1 && TryParseAngleDeg(args[0], out deg);
                        shear.X += MathF.Tan(deg * MathF.PI / 180f);
                        break;
                    }

                    case "skewy":
                    {
                        float deg = 0;
                        ok = args.Count == 1 && TryParseAngleDeg(args[0], out deg);
                        shear.Y += MathF.Tan(deg * MathF.PI / 180f);
                        break;
                    }

                    default:
                        error = $"unsupported transform function '{fn}()'";
                        return false;
                }

                if (!ok)
                {
                    error = $"invalid arguments for {fn}()";
                    return false;
                }
            }

            value = new CssTransformValue(translate, translatePct, scale, rot, shear);
            return true;
        }

        private static bool addTranslate(string arg, ref float px, ref float pct)
        {
            string a = arg.Trim();
            if (a.EndsWith('%'))
            {
                if (!tryParseNumber(a[..^1], out float p)) return false;
                pct += p / 100f;
                return true;
            }

            if (!TryParsePixels(a, out float v)) return false;
            px += v;
            return true;
        }

        #endregion

        #region Transitions, animations, easing

        /// <summary>
        /// Parses a <c>transition</c> shorthand. Each entry may list its parts in any order: the first time is the
        /// duration, the second time is the delay, an easing keyword is the timing function, anything else is the property.
        /// </summary>
        public static List<CssTransitionSpec> ParseTransitions(string raw, double defaultDelayMs = 0)
            => ParseTransitions(raw, defaultDelayMs, null);

        public static List<CssTransitionSpec> ParseTransitions(string raw, double defaultDelayMs, List<string>? warnings)
        {
            var result = new List<CssTransitionSpec>();
            if (raw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                return result;

            foreach (string entry in splitTopLevelCommas(raw))
            {
                string prop = "all";
                double? duration = null, delay = null;
                Easing easing = Easing.Out;

                foreach (string part in splitSpaceOutsideParens(entry))
                {
                    if (TryParseTimeMs(part, out double ms))
                    {
                        if (duration == null) duration = ms;
                        else delay = ms;
                    }
                    else if (TryParseEasing(part, out var e))
                        easing = e;
                    else if (part.Contains('('))
                        warnings?.Add($"unsupported timing function '{part}' (using ease)");
                    else
                        prop = part.ToLowerInvariant();
                }

                result.Add(new CssTransitionSpec(prop, duration ?? 0, easing, delay ?? defaultDelayMs));
            }

            return result;
        }

        public static Easing ParseEasing(string raw) => TryParseEasing(raw, out var e) ? e : Easing.OutQuint;

        /// <summary>
        /// Accepts CSS keywords (<c>linear</c>, <c>ease</c>, <c>ease-in</c>, <c>ease-out</c>, <c>ease-in-out</c>) and every
        /// osu.Framework <see cref="Easing"/> in kebab-case (<c>out-quint</c>, <c>in-out-expo</c>, <c>out-elastic</c>, ...).
        /// </summary>
        public static bool TryParseEasing(string raw, out Easing easing)
        {
            string s = raw.Trim().ToLowerInvariant();

            switch (s)
            {
                case "linear":
                    easing = Easing.None;
                    return true;

                case "ease":
                case "ease-out":
                    easing = Easing.Out;
                    return true;

                case "ease-in":
                    easing = Easing.In;
                    return true;

                case "ease-in-out":
                    easing = Easing.InOutQuad;
                    return true;
            }

            if (s.Length > 0 && char.IsLetter(s[0]) && !s.Contains('('))
            {
                string pascal = s.Replace("-", string.Empty, StringComparison.Ordinal);
                if (Enum.TryParse(pascal, ignoreCase: true, out easing) && Enum.IsDefined(easing))
                    return true;
            }

            easing = Easing.OutQuint;
            return false;
        }

        /// <summary>
        /// Parses the first entry of an <c>animation</c> shorthand:
        /// <c>name duration [easing] [delay] [iteration-count | infinite] [direction] [fill-mode]</c> in any order.
        /// </summary>
        public static bool TryParseAnimation(string raw, out CssAnimationSpec spec)
        {
            spec = default;
            var entries = splitTopLevelCommas(raw);
            if (entries.Count == 0)
                return false;

            string? name = null;
            double? duration = null, delay = null;
            double iterations = 1;
            Easing easing = Easing.Out;
            var direction = CssAnimationDirection.Normal;
            bool forwards = false, backwards = false;

            foreach (string part in splitSpaceOutsideParens(entries[0]))
            {
                string p = part.ToLowerInvariant();

                if (TryParseTimeMs(p, out double ms))
                {
                    if (duration == null) duration = ms;
                    else delay = ms;
                    continue;
                }

                switch (p)
                {
                    case "infinite":
                        iterations = double.PositiveInfinity;
                        continue;

                    case "normal":
                        direction = CssAnimationDirection.Normal;
                        continue;

                    case "reverse":
                        direction = CssAnimationDirection.Reverse;
                        continue;

                    case "alternate":
                        direction = CssAnimationDirection.Alternate;
                        continue;

                    case "alternate-reverse":
                        direction = CssAnimationDirection.AlternateReverse;
                        continue;

                    case "forwards":
                        forwards = true;
                        continue;

                    case "backwards":
                        backwards = true;
                        continue;

                    case "both":
                        forwards = backwards = true;
                        continue;

                    case "running":
                    case "paused":
                        continue;
                }

                if (double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out double count))
                {
                    iterations = Math.Max(0, count);
                    continue;
                }

                // Like CSS, keywords win over the name: a keyframes rule can't be called "linear" or "out-quint".
                if (p != "none" && TryParseEasing(p, out var e))
                {
                    easing = e;
                    continue;
                }

                if (part.Contains('('))
                    continue; // unsupported timing function (cubic-bezier/steps) => keep the default easing

                name ??= part;
            }

            if (name == null || name.Equals("none", StringComparison.OrdinalIgnoreCase))
                return false;

            spec = new CssAnimationSpec(name, duration ?? 0, easing, delay ?? 0, iterations, direction, forwards, backwards);
            return true;
        }

        #endregion

        #region osu-specific keywords

        public static Anchor ParseAnchor(string raw) => TryParseAnchor(raw, out var a) ? a : Anchor.TopLeft;

        /// <summary>
        /// Accepts <c>top-left</c>, <c>centre</c>/<c>center</c>, <c>bottom-centre</c>, ... as well as space-separated
        /// CSS-style pairs (<c>left top</c>, <c>center bottom</c>).
        /// </summary>
        public static bool TryParseAnchor(string raw, out Anchor anchor)
        {
            string s = raw.Trim().ToLowerInvariant().Replace("center", "centre", StringComparison.Ordinal);
            anchor = Anchor.TopLeft;

            var tokens = s.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length is 0 or > 2)
                return false;

            Anchor x = Anchor.x1, y = Anchor.y1;

            foreach (string t in tokens)
            {
                switch (t)
                {
                    case "left": x = Anchor.x0; break;
                    case "right": x = Anchor.x2; break;
                    case "top": y = Anchor.y0; break;
                    case "bottom": y = Anchor.y2; break;
                    case "centre": break;
                    default: return false;
                }
            }

            anchor = x | y;
            return true;
        }

        public static FillDirection ParseFillDirection(string raw) => raw.Trim().ToLowerInvariant() switch
        {
            "horizontal" or "row"  => FillDirection.Horizontal,
            "vertical" or "column" => FillDirection.Vertical,
            _                      => FillDirection.Full,
        };

        public static bool TryParseFillDirection(string raw, out FillDirection direction)
        {
            string s = raw.Trim().ToLowerInvariant();
            direction = ParseFillDirection(s);
            return s is "horizontal" or "row" or "vertical" or "column" or "full" or "wrap";
        }

        public static Dimension[] ParseGridDimensions(string raw) => ParseGridDimensions(raw, null);

        public static Dimension[] ParseGridDimensions(string raw, List<string>? warnings)
        {
            var tokens = splitSpaceOutsideParens(raw);
            var dims = new Dimension[tokens.Count];
            float? firstFr = null;

            for (int i = 0; i < tokens.Count; i++)
            {
                string t = tokens[i].Trim().ToLowerInvariant();
                if (t == "auto")
                    dims[i] = new Dimension(GridSizeMode.AutoSize);
                else if (t.EndsWith("fr", StringComparison.Ordinal))
                {
                    dims[i] = new Dimension(GridSizeMode.Distributed);

                    float fr = ParseFloat(t[..^2], 1f);
                    if (firstFr == null) firstFr = fr;
                    else if (MathF.Abs(firstFr.Value - fr) > 1e-4f)
                        warnings?.Add($"'{raw}': unequal fr weights are not supported (all fr tracks share space equally)");
                }
                else if (t.EndsWith('%'))
                    dims[i] = new Dimension(GridSizeMode.Relative, ParseFloat(t));
                else
                    dims[i] = new Dimension(GridSizeMode.Absolute, TryParsePixels(t, out float px) ? px : 0);
            }

            return dims;
        }

        #endregion

        #region Helpers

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

        private static int findTopLevelComma(string s)
        {
            int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')') depth = Math.Max(0, depth - 1);
                else if (depth == 0 && s[i] == ',') return i;
            }

            return -1;
        }

        internal static List<string> splitTopLevelCommas(string s)
        {
            var list = new List<string>();
            int depth = 0;
            int start = 0;

            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')') depth = Math.Max(0, depth - 1);
                else if (depth == 0 && s[i] == ',')
                {
                    list.Add(s[start..i].Trim());
                    start = i + 1;
                }
            }

            string tail = s[start..].Trim();
            if (!string.IsNullOrEmpty(tail))
                list.Add(tail);

            return list;
        }

        internal static List<string> splitSpaceOutsideParens(string s)
        {
            var list = new List<string>();
            int depth = 0;
            int start = -1;

            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '(') depth++;
                else if (c == ')') depth = Math.Max(0, depth - 1);

                if (depth == 0 && char.IsWhiteSpace(c))
                {
                    if (start >= 0)
                    {
                        list.Add(s[start..i]);
                        start = -1;
                    }
                }
                else if (start < 0)
                {
                    start = i;
                }
            }

            if (start >= 0)
                list.Add(s[start..]);

            return list;
        }

        private static void skipWs(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos]))
                pos++;
        }

        #endregion
    }
}
