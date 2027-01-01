/* Copyright 2023-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Text.RegularExpressions;
using MongoDB.EntityFrameworkCore.Query.Expressions;

namespace MongoDB.EntityFrameworkCore.Query.NativeTranslation;

/// <summary>
/// Builds escaped/anchored regex text for a <see cref="MongoRegexExpression"/> term; shared by
/// <see cref="MongoQueryLanguageRenderer.RenderRegex"/> (constant) and <see cref="MongoPipelineFactory"/> (per execution).
/// </summary>
internal static class MongoRegexPatternBuilder
{
    /// <summary>The value of a regex parameter for which nothing can match, though the captured value isn't null.</summary>
    internal static readonly object NoTerm = new();

    /// <summary>A pattern that can never match (an empty negative lookahead), for a null <c>Regex.IsMatch</c> pattern.</summary>
    public const string NeverMatchPattern = "(?!)";

    /// <summary>
    /// The regex options for <paramref name="regex"/>, shared by the constant and per-execution paths. A
    /// <see cref="MongoRegexKind.Pattern"/> carries its own options (mapped from <c>RegexOptions</c>). Otherwise "s" matches
    /// driver-LINQ and is inert (terms are escaped, so there is no bare "."); <c>Like</c> has no driver-LINQ precedent and
    /// is case-insensitive to match SQL LIKE collation and EF's spec suite.
    /// </summary>
    public static string GetOptions(MongoRegexExpression regex)
        => regex.Kind == MongoRegexKind.Pattern ? regex.PatternOptions
            : regex.Kind == MongoRegexKind.Like || regex.CaseInsensitive ? "is"
            : "s";

    /// <summary>
    /// The kind and polarity to render. "The first character is not X" is a pattern of its own: a negated match of "it is X" would also
    /// select an empty or missing string.
    /// </summary>
    public static (MongoRegexKind Kind, bool Negated) Polarity(MongoRegexExpression regex)
        => regex is { Kind: MongoRegexKind.FirstCharacter, Negated: true }
            ? (MongoRegexKind.OtherFirstCharacter, false)
            : (regex.Kind, regex.Negated);

    /// <summary>
    /// Escapes <paramref name="term"/> and anchors it per <paramref name="kind"/>, matching driver-LINQ v3's
    /// <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c> patterns. <see cref="MongoRegexKind.Pattern"/> is returned
    /// unescaped and unanchored: it is already a live .NET regex.
    /// </summary>
    public static string BuildPattern(string term, MongoRegexKind kind)
    {
        if (kind == MongoRegexKind.Like)
            return BuildLikePattern(term);

        // Pattern (Regex.IsMatch(field, pattern)): a live .NET pattern passed to PCRE unchanged, never escaped.
        if (kind == MongoRegexKind.Pattern)
            return term;

        // A captured char, which is only seen now. Half of a surrogate pair can't be written in a pattern.
        if (kind is MongoRegexKind.FirstCharacter or MongoRegexKind.OtherFirstCharacter && term is [var first] && char.IsSurrogate(first))
        {
            throw new NativeTranslationNotSupportedException(
                "The first character of a string can't be compared with half of a surrogate pair.");
        }

        var escaped = Escape(term);
        return kind switch
        {
            MongoRegexKind.StartsWith or MongoRegexKind.FirstCharacter => "^" + escaped,
            MongoRegexKind.OtherFirstCharacter => "^(?!" + escaped + ")[\\s\\S]",
            // "\z", not "$": "$" also matches before a trailing "\n", so "a\n" would end with "a".
            MongoRegexKind.EndsWith => escaped + "\\z",
            MongoRegexKind.Contains => escaped,
            MongoRegexKind.Exact => "^" + escaped + "\\z",
            _ => throw new NativeTranslationNotSupportedException($"Unsupported regex kind '{kind}'.")
        };
    }

    /// <summary>
    /// <see cref="Regex.Escape"/> plus NUL: a BSON regex pattern is a C string, so a raw NUL would end the pattern
    /// early, silently dropping the rest of the term (and any anchor). Everything else <see cref="Regex.Escape"/>
    /// leaves alone (<c>]</c>, <c>}</c>, control characters, non-ASCII) is literal to PCRE outside a character class.
    /// </summary>
    private static string Escape(string text)
        => Regex.Escape(text).Replace("\0", "\\x00");

    /// <summary>
    /// Converts a SQL LIKE pattern (<c>%</c>, <c>_</c>) to a whole-string-anchored regex. No escape character
    /// (that overload declines); <c>[</c>/<c>]</c>/<c>^</c> are literal, per ANSI LIKE rather than T-SQL.
    /// </summary>
    private static string BuildLikePattern(string term)
    {
        var pattern = new System.Text.StringBuilder("^");
        foreach (var ch in term)
        {
            pattern.Append(ch switch
            {
                '%' => ".*",
                '_' => ".",
                _ => Escape(ch.ToString())
            });
        }

        // "\z", not "$": "$" also matches before a trailing "\n", so "ABC\n" would match "AB_".
        pattern.Append("\\z");
        return pattern.ToString();
    }
}
