using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TournamentParser.Util
{
    /// <summary>
    /// Smogon answered with a bot check instead of the requested content.
    /// The crawl stops so that the stored state and the output are not overwritten with empty results.
    /// </summary>
    public class SmogonAccessBlockedException : Exception
    {
        public string Url { get; }

        public SmogonAccessBlockedException(string url)
            : base($"Smogon returned a bot check instead of the page {url}. The crawl was stopped; the output files were left untouched.")
        {
            Url = url;
        }
    }

    /// <summary>
    /// A page did not look like the expected forum page (changed markup, error page, ...).
    /// The crawl stops so that the stored state and the output are not overwritten with empty results.
    /// </summary>
    public class UnexpectedPageException : Exception
    {
        public string Url { get; }

        public UnexpectedPageException(string url, string reason)
            : base($"Unexpected content at {url}: {reason}. The crawl was stopped; the output files were left untouched.")
        {
            Url = url;
        }
    }

    /// <summary>The crawl reached <c>CollectorOptions.MaxRequests</c>; the next run continues where this one stopped.</summary>
    public class RequestBudgetExhaustedException : Exception
    {
        public RequestBudgetExhaustedException(int maxRequests)
            : base($"The request budget of {maxRequests} requests is used up. The crawl was stopped; the next run continues from here.")
        {
        }
    }

    internal static partial class SmogonPages
    {
        // The parts of a thread page that the scanner reads as lines of their own. The last text line of a post ends before
        // the closing tags around the text; the names of those who reacted are no text of the post.
        [GeneratedRegex("<h1 class=\"p-title-value\">.*?</h1>|<dd class=\"blockStatus-message\\b[^>]*>"
            + "|<article\\b(?:[^>\"]|\"[^\"]*\")*>|</article>|<h4 class=\"message-name\">.*?</h4>|<header class=\"message-attribution\\b[^>]*>"
            + "|<time\\b(?<=<a [^>]*>\\s*<time).*?</time>|<quotable-text\\b[^>]*>|(?:(?<=</div>\\s*)</div>\\s*)?</quotable-text>|<br ?/?>|<div class=\"reactionsBar\\b.*?</div>", RegexOptions.Singleline)]
        private static partial Regex LinePartRegex();

        /// <summary>
        /// A thread page with the line breaks that the scanner needs. Since 2026-12-14 Smogon leaves out those between the tags,
        /// so a line can hold the end of one post and the start of the next. Older pages have them already.
        /// </summary>
        public static string BreakLines(string html)
        {
            var lines = new StringBuilder(html.Length);
            var end = 0;
            foreach (Match part in LinePartRegex().Matches(html))
            {
                lines.Append(html, end, part.Index - end);
                end = part.Index + part.Length;
                var before = html.AsSpan(0, part.Index).TrimEnd(" \t");
                if (!part.ValueSpan.StartsWith("<br") && !before.IsEmpty && before[^1] != '\n')
                {
                    lines.Append(part.ValueSpan.SequenceEqual("</article>") ? "\n\t" : "\n");
                }
                lines.Append(part.ValueSpan);
                if (end < html.Length && html[end] is not ('\n' or '\r'))
                {
                    lines.Append('\n');
                }
            }
            return lines.Append(html, end, html.Length - end).ToString();
        }

        /// <summary>
        /// Start of a post until 2026-11-13. <see cref="ThreadScanner.SmogonThreadScanner"/> keeps these lines when it
        /// stores a page, so pages stored before then carry this form.
        /// </summary>
        private const string PostStartUntil20261113 = "<article class=\"message message--post js-post js-inlineModContainer";

        /// <summary>Start of a post since 2026-11-14 (followed by js-inlineModContainer until 2026-11-23).</summary>
        private const string PostStart = "<article class=\"message js-post";

        /// <summary>
        /// Whether the line opens a post that the scanner counts, in either markup. The first post of an article thread
        /// ("message message--article js-post") never counted.
        /// </summary>
        public static bool IsPostStart(string line) => line.Contains(PostStart) || line.Contains(PostStartUntil20261113);

        // Any post in either markup, the first post of an article thread included.
        [GeneratedRegex("<article class=\"message [^\"]*\\bjs-post\\b")]
        private static partial Regex AnyPostStartRegex();

        /// <summary>Whether a page or a stored page contains a post.</summary>
        public static bool ContainsPost(string html) => AnyPostStartRegex().IsMatch(html);

        /// <summary>The post's author until 2026-11-25.</summary>
        public const string AuthorMarker = "data-author=\"";

        /// <summary>Since 2026-11-26 the name line of a post holds its author: id, profile link and name.</summary>
        [GeneratedRegex("<h4 class=\"message-name\"><member-tooltip user-id=\"(\\d+)\"><a href=\"([^\"]*)\"[^>]*>(?:<span[^>]*>)?([^<]*)<")]
        public static partial Regex AuthorLineRegex();

        public const string AttributionMarker = "<header class=\"message-attribution message-attribution--split\">";

        /// <summary>The line that closes a post starts with it.</summary>
        public const string PostEnd = "\t</article>";

        /// <summary>Whether the line opens the body of a post: an &lt;article&gt; until 2026-11-23, a &lt;quotable-text&gt; since then.</summary>
        public static bool IsPostBodyStart(string line) =>
            line.Contains("<article class=\"message-body js-selectToQuote\">") || line.Contains("<quotable-text class=\"message-body\">");

        [GeneratedRegex("<time\\b")]
        private static partial Regex TimeTagRegex();

        [GeneratedRegex("\\G<time\\b[^>]*?\\stitle=\"([^\"]*)\"")]
        private static partial Regex TimeTagTitleRegex();

        /// <summary>Whether the line holds the &lt;time&gt; tag that the scanner reads the post date from, after the attribution header.</summary>
        public static bool IsPostDateLine(string line) => TimeTagRegex().IsMatch(line);

        /// <summary>
        /// The date of a <see cref="IsPostDateLine"/> line as Smogon shows it (see <see cref="ToDisplayTime"/>); null if none can
        /// be read. It comes from the time of the tag (<see cref="GetTimestamp"/>), else from the title, which held the date
        /// until 2026-12-12 ("MMM d, yyyy at h:mm tt") and is gone since 2026-12-18.
        /// </summary>
        public static DateTime? GetPostDate(string line)
        {
            var time = TimeTagRegex().Match(line);
            if (!time.Success)
            {
                return null;
            }
            if (GetTimestamp(line, time.Index) is long timestamp)
            {
                return ToDisplayTime(timestamp);
            }
            var title = TimeTagTitleRegex().Match(line, time.Index).Groups[1].Value.Replace("at ", "");
            return DateTime.TryParseExact(title, "MMM d, yyyy h:mm tt", CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var date)
                ? date : null;
        }

        private static readonly TimeZoneInfo DisplayTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        /// <summary>A Unix time (seconds) as Smogon shows it to guests: US Eastern time, to the minute.</summary>
        public static DateTime ToDisplayTime(long timestamp) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(timestamp - timestamp % 60).UtcDateTime, DisplayTimeZone);

        [GeneratedRegex("\\sid=\"js-post-\\d+\"")]
        private static partial Regex PostIdRegex();

        /// <summary>
        /// The first marker the scanner or the collector reads that a post lacks, or null. Without this check a new post markup
        /// reads as posts without matches, as on 2026-11-24. The first post of an article thread is left out, as in the scanner.
        /// </summary>
        public static string? UnreadablePost(string html)
        {
            var starts = AnyPostStartRegex().Matches(html);
            for (var i = 0; i < starts.Count; i++)
            {
                var post = html[starts[i].Index..(i + 1 < starts.Count ? starts[i + 1].Index : html.Length)];
                var lines = Common.EnumerateLines(post).ToList();
                if (lines[0].Contains("message--article"))
                {
                    continue;
                }
                var header = lines.FindIndex(line => line.Contains(AttributionMarker));
                var date = header == -1 ? null : lines.Skip(header + 1).FirstOrDefault(IsPostDateLine);
                var missing = !IsPostStart(lines[0]) ? "known start (" + lines[0].Trim() + ")"
                    : !lines.Skip(1).Any(line => line.Contains(AuthorMarker) || AuthorLineRegex().IsMatch(line)) ? "author (data-author or name line)"
                    : !PostIdRegex().IsMatch(post) ? "id=\"js-post-N\""
                    : header == -1 ? "attribution header"
                    : date == null || GetPostDate(date) == null ? "date"
                    : !lines.Any(IsPostBodyStart) ? "known body"
                    : lines.Count(line => line.StartsWith(PostEnd)) != 1 ? "single end"
                    : null;
                if (missing != null)
                {
                    return $"post {i + 1} has no {missing}";
                }
            }
            return null;
        }

        public const string LockedMarker = "blockStatus-message--locked";

        public const string TitleMarker = "<h1 class=\"p-title-value\">";

        /// <summary>Page 1 is requested without suffix, since ".../page-1" answers with a redirect (one extra request).</summary>
        public static string PageUrl(string baseUrl, int page) => page <= 1 ? baseUrl : baseUrl + "page-" + page;

        /// <summary>
        /// Smogon's proof-of-work page ("Checking your browser...", cookie xf_smogon_gate, since 2026-11-24 forum_gate). Real
        /// forum pages always carry a XenForo template name, so a post that merely mentions the gate does not count.
        /// </summary>
        public static bool IsBotCheck(string html) =>
            !HasTemplate(html) && (html.Contains("xf_smogon_gate") || html.Contains("forum_gate=") || html.Contains("Checking your browser"));

        /// <summary>
        /// Whether the page names the XenForo template (any one if null): data-template="forum_list" until 2026-11-23, since
        /// then only the class template-forum_list on the &lt;html&gt; tag.
        /// </summary>
        public static bool HasTemplate(string html, string? template = null)
        {
            var name = template == null ? "[^\"\\s]+" : Regex.Escape(template);
            return Regex.IsMatch(html, "<html\\b[^>]*\\sclass=\"(?:[^\"]*\\s)?template-" + name + "[\"\\s]")
                || Regex.IsMatch(html, "data-template=\"" + name + "\"");
        }

        /// <summary>Forum index and forum listing pages carry the XenForo template name.</summary>
        public static void EnsureTemplate(string html, string url, string template)
        {
            if (IsBotCheck(html))
            {
                throw new SmogonAccessBlockedException(url);
            }
            if (!HasTemplate(html, template))
            {
                throw new UnexpectedPageException(url, "expected the XenForo template '" + template + "'");
            }
        }

        public static void EnsureThreadPage(string html, string url)
        {
            if (IsBotCheck(html))
            {
                throw new SmogonAccessBlockedException(url);
            }
            if (!ContainsPost(html))
            {
                throw new UnexpectedPageException(url, "the page contains no posts");
            }
            if (UnreadablePost(html) is string reason)
            {
                throw new UnexpectedPageException(url, reason);
            }
        }

        /// <summary>
        /// Whether a page stored by version 2.x holds real thread content. 2.x also stored bot checks and error pages,
        /// which leave an empty page behind.
        /// </summary>
        public static bool IsUsableStoredPage(string? storedPage) => storedPage != null && ContainsPost(storedPage);

        [GeneratedRegex("class=\"pageNav-page[^\"]*\"[^>]*>\\s*<a[^>]*>\\s*(\\d+)\\s*</a>")]
        private static partial Regex PageNavPageRegex();

        public static int GetNumberOfPages(string html)
        {
            var pages = 1;
            if (!html.Contains("<nav class=\"pageNavWrapper"))
            {
                return pages;
            }
            foreach (Match match in PageNavPageRegex().Matches(html))
            {
                if (int.TryParse(match.Groups[1].Value, out var page) && page > pages)
                {
                    pages = page;
                }
            }
            return pages;
        }

        [GeneratedRegex("class=\"pageNav-page pageNav-page--current[^\"]*\"[^>]*>\\s*<a[^>]*>\\s*(\\d+)\\s*</a>")]
        private static partial Regex CurrentPageRegex();

        /// <summary>The page shown, from the page navigation (a post link like ".../post-123" lands on the page of the post).</summary>
        public static int GetCurrentPage(string html)
        {
            var current = CurrentPageRegex().Match(html);
            return current.Success && int.TryParse(current.Groups[1].Value, out var page) ? page : 1;
        }

        [GeneratedRegex("\\.(\\d+)/?$")]
        private static partial Regex NodeIdRegex();

        /// <summary>The last path segment of a forum URL (".../forums/tournaments.34/" is "tournaments.34", ".../forums/gen1/" is "gen1").</summary>
        public static string GetForumKey(string forumUrl)
        {
            var path = forumUrl.TrimEnd('/');
            return path[(path.LastIndexOf('/') + 1)..];
        }

        /// <summary>The node ID of a forum URL (".../forums/tournaments.34/" is 34), null if there is none (".../forums/gen1/").</summary>
        public static long? GetForumId(string forumUrl)
        {
            var id = NodeIdRegex().Match(forumUrl);
            return id.Success ? long.Parse(id.Groups[1].Value) : null;
        }

        // XenForo leaves out the slug (".../threads/123/") when a title has no URL-safe characters.
        [GeneratedRegex("/threads/(?:[^/]*\\.)?(\\d+)/?$")]
        private static partial Regex ThreadIdRegex();

        public static bool TryGetThreadId(string threadUrl, out long threadId)
        {
            var match = ThreadIdRegex().Match(threadUrl);
            threadId = 0;
            return match.Success && long.TryParse(match.Groups[1].Value, out threadId);
        }

        [GeneratedRegex("<link rel=\"canonical\" href=\"([^\"]+)\"")]
        private static partial Regex CanonicalLinkRegex();

        /// <summary>The ID of the thread that page 1 of a thread shows, which is another one for a merged thread; null if it names none.</summary>
        public static long? GetShownThreadId(string html) =>
            CanonicalLinkRegex().Match(html) is { Success: true } link && TryGetThreadId(link.Groups[1].Value, out var threadId) ? threadId : null;

        [GeneratedRegex("<ul class=\"p-breadcrumbs\\b.*?</ul>", RegexOptions.Singleline)]
        private static partial Regex BreadcrumbsRegex();

        [GeneratedRegex("<a href=\"(?:https://www\\.smogon\\.com)?(/forums/forums/[^\"]+)\"")]
        private static partial Regex ForumLinkRegex();

        /// <summary>The URL of the forum a thread page belongs to, the last one of its breadcrumbs; null if it shows none.</summary>
        public static string? GetForumOfThread(string html) =>
            ForumLinkRegex().Matches(BreadcrumbsRegex().Match(html).Value).LastOrDefault() is { } forum ? Common.SmogonBaseUrl + forum.Groups[1].Value : null;

        /// <summary>
        /// The thread title of a line containing <see cref="TitleMarker"/>, cut out the way the scanner does it
        /// (text after any prefix label), HTML-decoded so that it compares to the title of a forum listing.
        /// </summary>
        public static string ExtractThreadTitle(string titleLine)
        {
            var title = titleLine[..titleLine.LastIndexOf('<')];
            title = title[(title.LastIndexOf('>') + 1)..];
            return WebUtility.HtmlDecode(title).Trim();
        }

        // Until 2026-11-25 the <time> tag carried data-timestamp; since 2026-11-26 a <dynamic-time timestamp> inside it does.
        [GeneratedRegex("\\G<time\\b[^>]*?(?:\\sdata-timestamp=\"(\\d+)\"|>\\s*<dynamic-time\\b[^>]*?\\stimestamp=\"(\\d+)\")")]
        private static partial Regex TimeTagTimestampRegex();

        // ISO 8601: UTC ("2026-12-09T00:35:14Z") since 2026-11-24, with the offset ("2021-03-22T00:15:03-0400") before.
        [GeneratedRegex("\\G<time\\b[^>]*?\\sdatetime=\"([^\"]+)\"")]
        private static partial Regex TimeTagDateTimeRegex();

        /// <summary>
        /// The Unix time (seconds) of the &lt;time&gt; tag that starts at <paramref name="index"/>, from its timestamp or else its
        /// datetime attribute; null if it shows none.
        /// </summary>
        public static long? GetTimestamp(string html, int index)
        {
            var match = TimeTagTimestampRegex().Match(html, index);
            if (match.Success)
            {
                return long.Parse(match.Groups[match.Groups[1].Success ? 1 : 2].Value);
            }
            var dateTime = TimeTagDateTimeRegex().Match(html, index);
            return dateTime.Success && DateTimeOffset.TryParseExact(dateTime.Groups[1].Value, "yyyy-MM-dd'T'HH:mm:ssK",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.ToUnixTimeSeconds() : null;
        }
    }
}
