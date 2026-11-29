// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace osu.Framework.Graphics.Declarative.Razor
{
    /// <summary>
    /// Minimal, tolerant HTML fragment parser for the static markup Razor emits as <c>Markup</c> frames
    /// (and for skin <c>&lt;skin-insert&gt;</c> bodies). Handles void elements (<c>&lt;input&gt;</c>), bare attributes,
    /// unquoted values, entities, comments and unclosed tags — unlike an XML parser, it never drops a whole chunk.
    /// </summary>
    public static class HtmlFragmentParser
    {
        public abstract class HtmlNode
        {
        }

        public sealed class HtmlText : HtmlNode
        {
            public string Text { get; }

            public HtmlText(string text)
            {
                Text = text;
            }
        }

        public sealed class HtmlElement : HtmlNode
        {
            public string Tag { get; }
            public List<KeyValuePair<string, string>> Attributes { get; } = new();
            public List<HtmlNode> Children { get; } = new();

            public HtmlElement(string tag)
            {
                Tag = tag;
            }
        }

        private static readonly HashSet<string> void_elements = new(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
        };

        public static List<HtmlNode> Parse(string html, List<string>? warnings = null)
        {
            var root = new HtmlElement("#root");
            var stack = new Stack<HtmlElement>();
            stack.Push(root);

            int i = 0;
            var text = new StringBuilder();

            void flushText()
            {
                if (text.Length == 0) return;

                stack.Peek().Children.Add(new HtmlText(WebUtility.HtmlDecode(text.ToString())));
                text.Clear();
            }

            while (i < html.Length)
            {
                char c = html[i];

                if (c != '<')
                {
                    text.Append(c);
                    i++;
                    continue;
                }

                // Comment
                if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                {
                    flushText();
                    int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? html.Length : end + 3;
                    continue;
                }

                // Closing tag
                if (i + 1 < html.Length && html[i + 1] == '/')
                {
                    flushText();
                    int end = html.IndexOf('>', i + 2);
                    if (end < 0)
                    {
                        warnings?.Add("unterminated closing tag");
                        break;
                    }

                    string closeTag = html[(i + 2)..end].Trim();
                    i = end + 1;

                    // Pop up to (and including) the matching open element; ignore stray closing tags.
                    bool found = false;
                    foreach (var el in stack)
                    {
                        if (el != root && el.Tag.Equals(closeTag, StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        warnings?.Add($"stray closing tag </{closeTag}>");
                        continue;
                    }

                    while (stack.Count > 1)
                    {
                        var popped = stack.Pop();
                        if (popped.Tag.Equals(closeTag, StringComparison.OrdinalIgnoreCase))
                            break;

                        warnings?.Add($"<{popped.Tag}> was not closed");
                    }

                    continue;
                }

                // Opening tag
                int nameStart = i + 1;
                int p = nameStart;
                while (p < html.Length && (char.IsLetterOrDigit(html[p]) || html[p] is '-' or '_' or ':' or '.'))
                    p++;

                if (p == nameStart)
                {
                    // Not a tag ("a < b"), treat literally.
                    text.Append(c);
                    i++;
                    continue;
                }

                flushText();

                var element = new HtmlElement(html[nameStart..p]);
                bool selfClosing = false;

                while (p < html.Length)
                {
                    while (p < html.Length && char.IsWhiteSpace(html[p])) p++;
                    if (p >= html.Length) break;

                    if (html[p] == '>')
                    {
                        p++;
                        break;
                    }

                    if (html[p] == '/' && p + 1 < html.Length && html[p + 1] == '>')
                    {
                        selfClosing = true;
                        p += 2;
                        break;
                    }

                    int attrStart = p;
                    while (p < html.Length && !char.IsWhiteSpace(html[p]) && html[p] is not ('=' or '>' or '/'))
                        p++;

                    if (p == attrStart)
                    {
                        p++; // stray '/' etc.
                        continue;
                    }

                    string attrName = html[attrStart..p];
                    string attrValue = string.Empty;

                    while (p < html.Length && char.IsWhiteSpace(html[p])) p++;

                    if (p < html.Length && html[p] == '=')
                    {
                        p++;
                        while (p < html.Length && char.IsWhiteSpace(html[p])) p++;

                        if (p < html.Length && (html[p] == '"' || html[p] == '\''))
                        {
                            char quote = html[p];
                            int close = html.IndexOf(quote, p + 1);
                            if (close < 0) close = html.Length;
                            attrValue = html[(p + 1)..close];
                            p = Math.Min(html.Length, close + 1);
                        }
                        else
                        {
                            int valStart = p;
                            while (p < html.Length && !char.IsWhiteSpace(html[p]) && html[p] != '>')
                                p++;
                            attrValue = html[valStart..p];
                        }
                    }

                    element.Attributes.Add(new KeyValuePair<string, string>(attrName, WebUtility.HtmlDecode(attrValue)));
                }

                i = p;
                stack.Peek().Children.Add(element);

                if (!selfClosing && !void_elements.Contains(element.Tag))
                    stack.Push(element);
            }

            flushText();

            while (stack.Count > 1)
                warnings?.Add($"<{stack.Pop().Tag}> was not closed");

            return root.Children;
        }

        /// <summary>
        /// Concatenated text content of a node list (used when markup ends up inside a text primitive).
        /// </summary>
        public static string GetText(IEnumerable<HtmlNode> nodes)
        {
            var sb = new StringBuilder();
            append(nodes, sb);
            return sb.ToString();

            static void append(IEnumerable<HtmlNode> list, StringBuilder sb)
            {
                foreach (var n in list)
                {
                    if (n is HtmlText t) sb.Append(t.Text);
                    else if (n is HtmlElement e) append(e.Children, sb);
                }
            }
        }
    }
}
