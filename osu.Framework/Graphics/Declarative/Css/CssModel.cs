// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;

namespace osu.Framework.Graphics.Declarative.Css
{
    public sealed class CssStylesheet
    {
        public string SourceName { get; }
        public List<CssRule> Rules { get; } = new();
        public Dictionary<string, CssKeyframes> Keyframes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> ParseWarnings { get; } = new();

        public CssStylesheet(string sourceName)
        {
            SourceName = sourceName;
        }
    }

    public sealed class CssRule
    {
        public List<CssSelector> Selectors { get; } = new();
        public List<CssDeclaration> Declarations { get; } = new();
        public bool IsStartingStyle { get; set; }
        public int SourceOrder { get; set; }
    }

    public readonly record struct CssDeclaration(string Property, string Value, bool Important = false);

    public enum CssCombinator
    {
        None,

        /// <summary><c>A B</c></summary>
        Descendant,

        /// <summary><c>A &gt; B</c></summary>
        Child,

        /// <summary><c>A + B</c></summary>
        AdjacentSibling,

        /// <summary><c>A ~ B</c></summary>
        GeneralSibling,
    }

    public enum CssAttributeOperator
    {
        /// <summary><c>[attr]</c></summary>
        Exists,

        /// <summary><c>[attr=v]</c></summary>
        Equals,

        /// <summary><c>[attr~=v]</c></summary>
        Includes,

        /// <summary><c>[attr^=v]</c></summary>
        Prefix,

        /// <summary><c>[attr$=v]</c></summary>
        Suffix,

        /// <summary><c>[attr*=v]</c></summary>
        Substring,

        /// <summary><c>[attr|=v]</c></summary>
        DashMatch,
    }

    public readonly record struct CssAttributeMatcher(string Name, string? Value, CssAttributeOperator Operator = CssAttributeOperator.Equals)
    {
        public bool Matches(string? actual)
        {
            if (actual == null)
                return false;

            if (Operator == CssAttributeOperator.Exists || Value == null)
                return true;

            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;

            return Operator switch
            {
                CssAttributeOperator.Equals => string.Equals(actual, Value, cmp),
                CssAttributeOperator.Includes => includesToken(actual, Value),
                CssAttributeOperator.Prefix => Value.Length > 0 && actual.StartsWith(Value, cmp),
                CssAttributeOperator.Suffix => Value.Length > 0 && actual.EndsWith(Value, cmp),
                CssAttributeOperator.Substring => Value.Length > 0 && actual.Contains(Value, cmp),
                CssAttributeOperator.DashMatch => string.Equals(actual, Value, cmp) || actual.StartsWith(Value + "-", cmp),
                _ => false,
            };
        }

        private static bool includesToken(string actual, string token)
        {
            foreach (string t in actual.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(t, token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Structural pseudo-classes that depend on a node's position among its siblings.
    /// </summary>
    [Flags]
    public enum CssStructuralPseudo
    {
        None = 0,
        FirstChild = 1 << 0,
        LastChild = 1 << 1,
        OnlyChild = 1 << 2,
        Empty = 1 << 3,
    }

    /// <summary>
    /// <c>:nth-child(an+b)</c> / <c>:nth-last-child(an+b)</c>: matches 1-based positions <c>a*n + b</c> for some <c>n &gt;= 0</c>.
    /// </summary>
    public readonly record struct CssNthConstraint(bool FromEnd, int A, int B)
    {
        public bool Matches(int position)
        {
            if (A == 0)
                return position == B;

            int diff = position - B;
            return diff % A == 0 && diff / A >= 0;
        }
    }

    /// <summary>
    /// CSS specificity as the standard (ids, classes/attributes/pseudo-classes, types) triple.
    /// </summary>
    public readonly record struct CssSpecificity(int Ids, int Classes, int Types) : IComparable<CssSpecificity>
    {
        public static CssSpecificity operator +(CssSpecificity a, CssSpecificity b) => new(a.Ids + b.Ids, a.Classes + b.Classes, a.Types + b.Types);

        public int CompareTo(CssSpecificity other)
        {
            int c = Ids.CompareTo(other.Ids);
            if (c != 0) return c;

            c = Classes.CompareTo(other.Classes);
            return c != 0 ? c : Types.CompareTo(other.Types);
        }

        public override string ToString() => $"{Ids},{Classes},{Types}";
    }

    /// <summary>
    /// A compound selector (e.g. <c>MenuButton[variant="play"]:hover::part(bg):active</c>).
    /// </summary>
    public sealed class CssSimpleSelector
    {
        public string? TagName { get; set; }
        public bool IsUniversal { get; set; }
        public bool IsRoot { get; set; }
        public string? Id { get; set; }
        public List<string> Classes { get; } = new();
        public List<CssAttributeMatcher> Attributes { get; } = new();

        /// <summary>
        /// Pseudo-states required on the element itself (or, when <see cref="PartName"/> is set, on the owning component host).
        /// </summary>
        public StylePseudoState RequiredStates { get; set; }

        public CssStructuralPseudo Structural { get; set; }

        public List<CssNthConstraint> Nth { get; } = new();

        /// <summary>
        /// Compound selectors inside <c>:not(...)</c> — none of them may match.
        /// </summary>
        public List<CssSimpleSelector> Negations { get; } = new();

        /// <summary>
        /// Component-scoped part name (<c>::part(name)</c>).
        /// </summary>
        public string? PartName { get; set; }

        /// <summary>
        /// Pseudo-states written after <c>::part(...)</c> (e.g. <c>MenuButton::part(bg):hover</c>), which apply to the part itself.
        /// </summary>
        public StylePseudoState PartRequiredStates { get; set; }

        public CssCombinator CombinatorFromPrevious { get; set; } = CssCombinator.None;

        public CssSpecificity Specificity
        {
            get
            {
                int ids = Id != null ? 1 : 0;
                int classes = Classes.Count
                              + Attributes.Count
                              + System.Numerics.BitOperations.PopCount((uint)RequiredStates)
                              + System.Numerics.BitOperations.PopCount((uint)PartRequiredStates)
                              + System.Numerics.BitOperations.PopCount((uint)Structural)
                              + Nth.Count
                              + (IsRoot ? 1 : 0)
                              // Torii: ::part(...) is weighted like a class so part rules beat plain tag rules on the same node.
                              + (PartName != null ? 1 : 0);
                int types = !string.IsNullOrEmpty(TagName) && !IsUniversal ? 1 : 0;

                var spec = new CssSpecificity(ids, classes, types);

                // :not() takes the specificity of its most specific argument.
                CssSpecificity maxNeg = default;
                foreach (var n in Negations)
                {
                    var s = n.Specificity;
                    if (s.CompareTo(maxNeg) > 0)
                        maxNeg = s;
                }

                return spec + maxNeg;
            }
        }

        /// <summary>
        /// All pseudo-states referenced by this compound (including negations), used to skip restyles for irrelevant state changes.
        /// </summary>
        public StylePseudoState ReferencedStates
        {
            get
            {
                var s = RequiredStates | PartRequiredStates;
                foreach (var n in Negations)
                    s |= n.ReferencedStates;
                return s;
            }
        }
    }

    public sealed class CssSelector
    {
        public string RawText { get; }
        public List<CssSimpleSelector> Chain { get; } = new();

        /// <summary>
        /// Non-null when the selector could not be parsed (or uses unsupported syntax). Invalid selectors never match.
        /// </summary>
        public string? Error { get; set; }

        public bool IsValid => Error == null && Chain.Count > 0;

        public CssSpecificity Specificity
        {
            get
            {
                CssSpecificity sum = default;
                for (int i = 0; i < Chain.Count; i++)
                    sum += Chain[i].Specificity;
                return sum;
            }
        }

        public bool UsesSiblingCombinators
        {
            get
            {
                foreach (var s in Chain)
                {
                    if (s.CombinatorFromPrevious is CssCombinator.AdjacentSibling or CssCombinator.GeneralSibling || s.Structural != CssStructuralPseudo.None || s.Nth.Count > 0)
                        return true;
                }

                return false;
            }
        }

        public CssSelector(string rawText)
        {
            RawText = rawText;
        }
    }

    public sealed class CssKeyframes
    {
        public string Name { get; }
        public List<CssKeyframeStop> Stops { get; } = new();

        public CssKeyframes(string name)
        {
            Name = name;
        }
    }

    public sealed class CssKeyframeStop
    {
        public float Progress { get; set; } // 0.0 -> 1.0
        public List<CssDeclaration> Declarations { get; } = new();
    }

    public readonly record struct CssTransitionSpec(
        string Property,
        double DurationMs,
        Easing Easing,
        double DelayMs);
}
