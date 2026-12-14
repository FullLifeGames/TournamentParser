#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TournamentParser.Tests.TestSupport
{
    /// <summary>
    /// A small Smogon forum in its markup since 2026-12-14: forum index, forum listings (sorted by latest
    /// post, with their subforums) and thread pages. Change the model between runs and call <see cref="Serve"/> again to publish the new state.
    /// </summary>
    public class FakeForum
    {
        public const string BaseUrl = "https://www.smogon.com";
        public const string IndexUrl = BaseUrl + "/forums/";

        public class Thread
        {
            public long Id { get; set; }
            public string Slug { get; set; } = "thread";
            public string Title { get; set; } = "Thread";
            public bool Locked { get; set; }
            public bool Sticky { get; set; }
            /// <summary>Posts per page; page 1 starts with the tournament post.</summary>
            public List<List<SyntheticPages.Post>> Pages { get; set; } = new();

            public string Path => $"/forums/threads/{Slug}.{Id}/";
            public string Url => BaseUrl + Path;

            public SyntheticPages.Post LatestPost => Pages.Last(page => page.Count > 0).Last();

            public long LatestPostTimestamp => ToTimestamp(LatestPost.DateTitle);

            public string PageUrl(int page) => page <= 1 ? Url : Url + "page-" + page;
        }

        public class Forum
        {
            public string Title { get; set; } = "Forum";
            public string Path { get; set; } = "/forums/forums/forum.1/";
            public List<Thread> Threads { get; } = new();
            public List<Forum> SubForums { get; } = new();

            public string Url => BaseUrl + Path;

            public long LatestPostTimestamp => Threads.Select(thread => thread.LatestPostTimestamp)
                .Concat(SubForums.Select(subForum => subForum.LatestPostTimestamp))
                .DefaultIfEmpty(0)
                .Max();

            public IEnumerable<Forum> Descendants => SubForums.SelectMany(subForum => subForum.Descendants.Prepend(subForum));

            public string PageUrl(int page) => page <= 1 ? Url : Url + "page-" + page;
        }

        /// <summary>Sections shown as nodes on the forum index.</summary>
        public List<Forum> Sections { get; } = new();

        public int ThreadsPerListingPage { get; set; } = 3;

        public IEnumerable<Forum> AllForums => Sections.SelectMany(section => section.Descendants.Prepend(section));

        /// <summary>Smogon shows its dates in US Eastern time.</summary>
        private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        public static long ToTimestamp(string dateTitle) => new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(
            DateTime.ParseExact(dateTitle.Replace("at ", ""), "MMM d, yyyy h:mm tt", CultureInfo.GetCultureInfo("en-US")), Eastern)).ToUnixTimeSeconds();

        public static string ToDateTitle(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Eastern)
            .ToString("MMM d, yyyy 'at' h:mm tt", CultureInfo.GetCultureInfo("en-US"));

        /// <summary>Since 2026-12-14 a space stands for the line breaks between and inside the tags.</summary>
        private static string WithoutLineBreaks(StringBuilder page) => Regex.Replace(page.ToString(), "\\s*\\n\\s*", " ");

        private long _nextPostId = 1;

        /// <summary>Posts younger than this are not in the search index yet.</summary>
        public TimeSpan SearchIndexLag { get; set; } = TimeSpan.Zero;

        /// <summary>Requests to the search (all URLs below /forums/search/) answered so far.</summary>
        public int SearchRequests { get; private set; }

        /// <summary>
        /// Maps every page of the forum in <paramref name="http"/>. Searches for replay posts and post links
        /// (".../post-123") are answered from the current state.
        /// </summary>
        public void Serve(FakeHttpMessageHandler http)
        {
            AssignPostIds();
            http.Fallback = Answer;
            http.Map(IndexUrl, IndexPage());
            foreach (var forum in AllForums)
            {
                var pageCount = ListingPageCount(forum);
                for (var page = 1; page <= pageCount; page++)
                {
                    http.Map(forum.PageUrl(page), ListingPage(forum, page));
                }
                foreach (var thread in forum.Threads)
                {
                    for (var page = 1; page <= thread.Pages.Count; page++)
                    {
                        http.Map(thread.PageUrl(page), ThreadPage(thread, page, forum));
                    }
                }
            }
        }

        /// <param name="forum">The forum that the page names in its breadcrumbs.</param>
        public static string ThreadPage(Thread thread, int page, Forum? forum = null)
        {
            var html = SyntheticPages.ThreadPage(WebUtility.HtmlEncode(thread.Title), thread.Pages[page - 1], thread.Pages.Count, thread.Locked, page);
            return forum == null ? html : html.Replace("<html> ", $"<html> <link rel=\"canonical\" href=\"{thread.PageUrl(page)}\" /> "
                + "<ul class=\"p-breadcrumbs \" itemscope>  <li itemprop=\"itemListElement\"> <a href=\"/forums/\" itemprop=\"item\"> <span itemprop=\"name\">Forums</span> </a> </li>  "
                + "<li itemprop=\"itemListElement\"> <a href=\"/forums/forums/parent-forum.1/\" itemprop=\"item\"> <span itemprop=\"name\">Parent Forum</span> </a> </li>  "
                + $"<li itemprop=\"itemListElement\"> <a href=\"{forum.Path}\" itemprop=\"item\"> <span itemprop=\"name\">{WebUtility.HtmlEncode(forum.Title)}</span> </a> </li>  </ul> ");
        }

        /// <summary>Post IDs stay the same once given, like on XenForo.</summary>
        private void AssignPostIds()
        {
            foreach (var post in AllForums.SelectMany(forum => forum.Threads).SelectMany(thread => thread.Pages).SelectMany(page => page))
            {
                if (post.PostId == 0)
                {
                    post.PostId = _nextPostId++;
                }
            }
        }

        private string? Answer(string url)
        {
            if (url.StartsWith(BaseUrl + "/forums/search/"))
            {
                SearchRequests++;
                return SearchPage(url);
            }
            var postLink = Regex.Match(url, @"/forums/threads/[^/]*\.(\d+)/post-(\d+)$");
            if (postLink.Success)
            {
                var thread = AllForums.SelectMany(forum => forum.Threads).FirstOrDefault(t => t.Id == long.Parse(postLink.Groups[1].Value));
                var postId = long.Parse(postLink.Groups[2].Value);
                var page = thread?.Pages.FindIndex(posts => posts.Any(post => post.PostId == postId)) ?? -1;
                return page >= 0 ? ThreadPage(thread!, page + 1) : null;
            }
            return null;
        }

        public const string ReplayMarker = "replay.pokemonshowdown.com";

        /// <summary>
        /// Smogon's search for replay posts, newest first: 10 results per page, cut off after 200 results. Supports the filters
        /// the crawler uses: forums (with subforums), a thread, and dates (UTC days: newer_than inclusive, older_than exclusive).
        /// Posts dated in the future count as not posted yet.
        /// </summary>
        public string SearchPage(string url)
        {
            var parameters = url[(url.IndexOf('?') + 1)..].Split('&')
                .Select(part => part.Split('=', 2))
                .Select(pair => (Key: Uri.UnescapeDataString(pair[0]), Value: pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : ""))
                .ToList();
            string? Get(string key) => parameters.FirstOrDefault(p => p.Key == key).Value;
            if (Get("keywords") != ReplayMarker)
            {
                throw new InvalidOperationException("The fake search only knows the replay query: " + url);
            }
            var newer = Get("c[newer_than]") is string n ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(n)).UtcDateTime : DateTime.MinValue;
            var older = Get("c[older_than]") is string o ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(o)).UtcDateTime : DateTime.MaxValue;
            long? threadId = Get("c[thread]") is string t ? long.Parse(t) : null;
            var nodeIds = parameters.Where(p => p.Key.StartsWith("c[nodes]")).Select(p => long.Parse(p.Value)).ToHashSet();
            var withSubForums = Get("c[child_nodes]") == "1";
            var page = Get("page") is string pageValue ? int.Parse(pageValue) : 1;

            IEnumerable<Forum> scope = AllForums;
            if (nodeIds.Count > 0)
            {
                scope = AllForums.Where(forum => nodeIds.Contains(NodeId(forum)))
                    .SelectMany(forum => withSubForums ? forum.Descendants.Prepend(forum) : new[] { forum })
                    .Distinct();
            }
            var hits = new List<(Forum Forum, Thread Thread, SyntheticPages.Post Post, int Position, DateTime Date)>();
            foreach (var forum in scope)
            {
                foreach (var thread in forum.Threads.Where(t => threadId == null || t.Id == threadId))
                {
                    // Smogon shows 25 posts per page; the synthetic pages hold fewer, as if the rest were posts without replays.
                    foreach (var (post, position) in thread.Pages.SelectMany((posts, pageIndex) => posts.Select((post, i) => (post, pageIndex * 25 + i + 1))))
                    {
                        var date = DateTimeOffset.FromUnixTimeSeconds(ToTimestamp(post.DateTitle)).UtcDateTime;
                        // Posts dated after now are posted after the search ran.
                        if (post.BodyLines.Any(line => line.Contains(ReplayMarker)) && date >= newer && date < older && date <= DateTime.UtcNow - SearchIndexLag)
                        {
                            hits.Add((forum, thread, post, position, date));
                        }
                    }
                }
            }
            var results = hits.OrderByDescending(hit => hit.Date).ThenByDescending(hit => hit.Position).Take(200).ToList();
            var pageCount = Math.Max(1, (results.Count + 9) / 10);

            var sb = new StringBuilder();
            sb.Append("<html lang=\"en-US\" class=\"template-search_results\">\n<body>\n");
            var otherParameters = string.Join("&amp;", parameters.Where(p => p.Key != "page").Select(p => p.Key + "=" + p.Value));
            if (pageCount > 1)
            {
                sb.Append("<nav class=\"pageNavWrapper pageNavWrapper--mixed\">\n<ul class=\"pageNav-main\">\n");
                for (var number = 1; number <= pageCount; number++)
                {
                    sb.Append($"<li class=\"pageNav-page \"><a href=\"/forums/search/1/?page={number}&amp;{otherParameters}\">{number}</a></li>\n");
                }
                sb.Append("</ul>\n");
                if (page < pageCount)
                {
                    sb.Append($"<a href=\"/forums/search/1/?page={page + 1}&amp;{otherParameters}\" class=\"pageNav-jump pageNav-jump--next\">Next</a>\n");
                }
                sb.Append("</nav>\n");
            }
            if (results.Count == 0)
            {
                sb.Append("<div class=\"blockMessage\">\nNo results found.\n</div>\n");
            }
            sb.Append("<ol class=\"block-body\">\n");
            foreach (var hit in results.Skip((page - 1) * 10).Take(10))
            {
                sb.Append($"<li class=\"block-row block-row--separated  js-inlineModContainer\" data-author=\"{hit.Post.Author}\">\n");
                sb.Append($"\t<h3 class=\"contentRow-title\">\n\t\t<a href=\"{hit.Thread.Path}{(hit.Position == 1 ? "" : "post-" + hit.Post.PostId)}\">{WebUtility.HtmlEncode(hit.Thread.Title)}</a>\n\t</h3>\n");
                sb.Append("\t<ul class=\"listInline listInline--bullet\">\n");
                if (hit.Position > 1)
                {
                    sb.Append($"\t\t<li>Post #{hit.Position:N0}</li>\n");
                }
                sb.Append($"\t\t<li>{SyntheticPages.TimeTag("u-dt", hit.Post.DateTitle)}</li>\n");
                sb.Append($"\t\t<li>Forum: <a href=\"{hit.Forum.Path}\">{WebUtility.HtmlEncode(hit.Forum.Title)}</a></li>\n");
                sb.Append("\t</ul>\n</li>\n");
            }
            sb.Append("</ol>\n</body>\n</html>\n");
            return WithoutLineBreaks(sb);
        }

        public static long NodeId(Forum forum) => long.Parse(Regex.Match(forum.Path, @"\.(\d+)/$").Groups[1].Value);

        public string IndexPage()
        {
            var sb = new StringBuilder();
            sb.Append("<html lang=\"en-US\" class=\"template-forum_list\">\n<body>\n");
            sb.Append("<div class=\"block block--category block--category1\">\n");
            foreach (var section in Sections)
            {
                AppendNode(sb, section, section.Descendants);
            }
            sb.Append("</div>\n</body>\n</html>\n");
            return WithoutLineBreaks(sb);
        }

        private int ListingPageCount(Forum forum) => Math.Max(1, (forum.Threads.Count(thread => !thread.Sticky) + ThreadsPerListingPage - 1) / ThreadsPerListingPage);

        public string ListingPage(Forum forum, int page)
        {
            var pageCount = ListingPageCount(forum);
            var sb = new StringBuilder();
            sb.Append("<html lang=\"en-US\" class=\"template-forum_view\">\n<body>\n");
            if (pageCount > 1)
            {
                AppendPageNav(sb, forum.Path, pageCount);
            }
            if (page == 1)
            {
                sb.Append("<div class=\"block block--nodes\">\n");
                foreach (var subForum in forum.SubForums)
                {
                    AppendNode(sb, subForum, subForum.SubForums);
                }
                sb.Append("</div>\n");
            }

            sb.Append("<div class=\"structItemContainer\">\n");
            var threads = new List<Thread>();
            if (page == 1)
            {
                threads.AddRange(forum.Threads.Where(thread => thread.Sticky).OrderByDescending(thread => thread.LatestPostTimestamp));
            }
            threads.AddRange(forum.Threads.Where(thread => !thread.Sticky)
                .OrderByDescending(thread => thread.LatestPostTimestamp)
                .Skip((page - 1) * ThreadsPerListingPage)
                .Take(ThreadsPerListingPage));
            foreach (var thread in threads)
            {
                AppendThreadItem(sb, thread);
            }
            sb.Append("</div>\n</body>\n</html>\n");
            return WithoutLineBreaks(sb);
        }

        private static void AppendNode(StringBuilder sb, Forum forum, IEnumerable<Forum> subNodeLinks)
        {
            sb.Append($"\t<div class=\"node node--id{Math.Abs(forum.Path.GetHashCode()) % 1000} node--depth2 node--unread\">\n");
            sb.Append("\t\t<div class=\"node-body\">\n");
            sb.Append("\t\t\t\t<h3 class=\"node-title\">\n");
            sb.Append($"\t\t\t\t\t<element-tooltip element=\"#node-description-1\" placement=\"right\"><a href=\"{forum.Path}\">{WebUtility.HtmlEncode(forum.Title)}</a></element-tooltip>\n");
            sb.Append("\t\t\t\t</h3>\n");
            sb.Append("\t\t<div class=\"node-subNodesFlat\">\n\t\t\t<ol class=\"node-subNodeFlatList\">\n");
            foreach (var subForum in subNodeLinks)
            {
                sb.Append($"\t<li>\n\t\t<a href=\"{subForum.Path}\" class=\"subNodeLink subNodeLink--unread\">\n");
                sb.Append($"\t\t\t<i class=\"fa--xf far fa-comments  subNodeLink-icon\"><svg><use href=\"/icons.svg#comments\"></use></svg></i>{WebUtility.HtmlEncode(subForum.Title)}\n");
                sb.Append("\t\t</a>\n\t</li>\n");
            }
            sb.Append("\t\t\t</ol>\n\t\t</div>\n");
            sb.Append("\t\t\t<div class=\"node-extra\">\n");
            var latest = forum.LatestPostTimestamp;
            if (latest > 0)
            {
                sb.Append($"\t\t\t\t<li>{SyntheticPages.TimeTag("node-extra-date u-dt", ToDateTitle(DateTimeOffset.FromUnixTimeSeconds(latest).UtcDateTime))}</li>\n");
            }
            else
            {
                sb.Append("\t\t\t\t<span class=\"node-extra-placeholder\">None</span>\n");
            }
            sb.Append("\t\t\t</div>\n\t\t</div>\n\t</div>\n");
        }

        private static void AppendThreadItem(StringBuilder sb, Thread thread)
        {
            sb.Append($"\t<div class=\"structItem structItem--thread js-inlineModContainer js-threadListItem-{thread.Id}\" data-author=\"Host\">\n");
            sb.Append("\t\t<div class=\"structItem-cell structItem-cell--main\" data-xf-init=\"touch-proxy\">\n");
            sb.Append("\t\t\t<ul class=\"structItem-statuses\">\n");
            if (thread.Locked)
            {
                sb.Append("\t\t\t\t<li><i class=\"structItem-status structItem-status--locked\" aria-hidden=\"true\" title=\"Locked\"></i></li>\n");
            }
            if (thread.Sticky)
            {
                sb.Append("\t\t\t\t<li><i class=\"structItem-status structItem-status--sticky\" aria-hidden=\"true\" title=\"Sticky\"></i></li>\n");
            }
            sb.Append("\t\t\t</ul>\n");
            sb.Append("\t\t\t<div class=\"structItem-title\">\n");
            sb.Append($"\t\t\t\t<preview-tooltip preview-url=\"{thread.Path}preview\"><a href=\"{thread.Path}\" class=\"\" data-tp-primary=\"on\"\n\t\t\t\t\t>\n\t\t\t\t\t{WebUtility.HtmlEncode(thread.Title)}\n\t\t\t\t</a></preview-tooltip>\n");
            sb.Append("\t\t\t</div>\n");
            if (thread.Pages.Count > 1)
            {
                sb.Append("\t\t\t<span class=\"structItem-pageJump\">\n");
                for (var page = Math.Max(2, thread.Pages.Count - 2); page <= thread.Pages.Count; page++)
                {
                    sb.Append($"\t\t\t\t<a href=\"{thread.Path}page-{page}\">{page}</a>\n");
                }
                sb.Append("\t\t\t</span>\n");
            }
            sb.Append("\t\t</div>\n");
            sb.Append("\t\t<div class=\"structItem-cell structItem-cell--latest\">\n");
            sb.Append($"\t\t\t<a href=\"{thread.Path}latest\" rel=\"nofollow\">{SyntheticPages.TimeTag("structItem-latestDate u-dt", thread.LatestPost.DateTitle)}</a>\n");
            sb.Append("\t\t</div>\n\t</div>\n");
        }

        private static void AppendPageNav(StringBuilder sb, string path, int pageCount)
        {
            sb.Append("<nav class=\"pageNavWrapper pageNavWrapper--mixed\">\n<ul class=\"pageNav-main\">\n");
            for (var page = 1; page <= pageCount; page++)
            {
                sb.Append($"<li class=\"pageNav-page \"><a href=\"{path}page-{page}\">{page}</a></li>\n");
            }
            sb.Append("</ul>\n</nav>\n");
        }
    }
}
