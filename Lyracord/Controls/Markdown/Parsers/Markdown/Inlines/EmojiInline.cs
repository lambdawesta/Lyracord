// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DSharpPlus.Entities;
using System.Collections.Generic;
using Unicord.Universal.Parsers.Core;
using Unicord.Universal.Parsers.Markdown.Helpers;

namespace Unicord.Universal.Parsers.Markdown.Inlines
{
    /// <summary>
    /// Represents a span containing emoji symbol.
    /// </summary>
    public partial class EmojiInline : MarkdownInline, IInlineLeaf
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EmojiInline"/> class.
        /// </summary>
        public EmojiInline()
            : base(MarkdownInlineType.Emoji)
        {
        }

        /// <summary>
        /// Returns the chars that if found means we might have a match.
        /// </summary>
        internal static void AddTripChars(List<InlineTripCharHelper> tripCharHelpers)
        {
            tripCharHelpers.Add(new InlineTripCharHelper() { FirstChar = ':', Method = InlineParseMethod.Emoji });
        }

        internal static InlineParseResult Parse(string markdown, int start, int maxEnd)
        {
            if (start >= maxEnd - 1 || markdown[start] != ':')
            {
                return null;
            }

            // Find the end of the span.
            var innerStart = start + 1;
            int innerEnd = Common.IndexOf(markdown, ':', innerStart, maxEnd);
            if (innerEnd == -1)
            {
                return null;
            }

            // Discord emoji shortcodes are 1..64 ASCII word/+/- chars; bail before allocating or touching UnicodeEmojis.
            int len = innerEnd - innerStart;
            if (len < 1 || len > 64)
            {
                return null;
            }

            for (int i = innerStart; i < innerEnd; i++)
            {
                char c = markdown[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '+'))
                {
                    return null;
                }
            }

            var emojiName = markdown.Substring(innerStart, len);

            if (DiscordEmoji.UnicodeEmojis.TryGetValue($":{emojiName}:", out var emojiCode))
            {
                var result = new EmojiInline { Text = emojiCode, Type = MarkdownInlineType.Emoji };
                return new InlineParseResult(result, start, innerEnd + 1);
            }

            return null;
        }

        /// <inheritdoc/>
        public string Text { get; set; }
    }
}