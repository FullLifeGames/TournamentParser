using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TournamentParser.Tests.TestSupport
{
    /// <summary>
    /// Builds minimal XenForo-shaped thread pages containing exactly the line
    /// markers SmogonThreadScanner keys on, in Smogon's markup since 2026-11-24 (dates: 2026-12-13).
    /// </summary>
    public static class SyntheticPages
    {
        public class Post
        {
            public string Author { get; set; } = "";
            public int UserId { get; set; }
            /// <summary>Rendered as <c>id="js-post-{PostId}"</c>; posts without one are numbered by their place on the page.</summary>
            public long PostId { get; set; }
            /// <summary>e.g. "Mar 22, 2021 at 12:15 AM" (US Eastern time, as Smogon shows it)</summary>
            public string DateTitle { get; set; } = "Mar 22, 2021 at 12:15 AM";
            public List<string> BodyLines { get; set; } = new();
        }

        public static string ThreadPage(string title, IEnumerable<Post> posts, int totalPages = 1, bool locked = false, int currentPage = 1)
        {
            var sb = new StringBuilder();
            sb.Append("<html>\n");
            sb.Append($"<h1 class=\"p-title-value\">{title}</h1>\n");
            if (locked)
            {
                sb.Append("\t\t\t\t\t\t<dd class=\"blockStatus-message blockStatus-message--locked\">\n");
                sb.Append("\t\t\t\t\t\t\tNot open for further replies.\n");
                sb.Append("\t\t\t\t\t\t</dd>\n");
            }
            if (totalPages > 1)
            {
                sb.Append("<nav class=\"pageNavWrapper pageNavWrapper--mixed\">\n");
                sb.Append(string.Join("", Enumerable.Range(1, totalPages)
                    .Select(p => $"<li class=\"pageNav-page{(p == currentPage ? " pageNav-page--current " : "")}\"><a href=\"/threads/x/page-{p}\">{p}</a></li>")));
                sb.Append('\n');
                sb.Append("</nav>\n");
            }
            foreach (var (post, index) in posts.Select((post, index) => (post, index)))
            {
                var lowerName = post.Author.ToLower().Replace(" ", "-");
                sb.Append("\t<article class=\"message js-post  \"\n");
                sb.Append($"\t\tdata-author=\"{post.Author}\"\n");
                sb.Append($"\t\tid=\"js-post-{(post.PostId > 0 ? post.PostId : index + 1)}\"\n");
                sb.Append("\t<header class=\"message-attribution message-attribution--split\">\n");
                sb.Append(TimeTag("u-dt", post.DateTitle)).Append('\n');
                sb.Append($"\t\t\t<h4 class=\"message-name\"><member-tooltip><a href=\"/forums/members/{lowerName}.{post.UserId}/\" class=\"username \" dir=\"auto\" data-user-id=\"{post.UserId}\">{post.Author}</a></member-tooltip></h4>\n");
                sb.Append("\t\t<quotable-text class=\"message-body\">\n");
                foreach (var bodyLine in post.BodyLines)
                {
                    sb.Append(bodyLine).Append('\n');
                }
                sb.Append("\t\t</quotable-text>\n");
                sb.Append("\t</article>\n");
            }
            sb.Append("</html>\n");
            return sb.ToString();
        }

        /// <summary>A date ("Mar 22, 2021 at 12:15 AM") as Smogon marks it up since 2026-12-13: the title holds the time and the age.</summary>
        public static string TimeTag(string cssClass, string dateTitle)
        {
            var parts = dateTitle.Split(" at ");
            var timestamp = FakeForum.ToTimestamp(dateTitle);
            return $"<time  class=\"{cssClass}\" dir=\"auto\" datetime=\"{System.DateTimeOffset.FromUnixTimeSeconds(timestamp):yyyy-MM-ddTHH:mm:ssZ}\" title=\"{parts[1]} (37 days, 17 hours, 57 minutes ago)\"><dynamic-time timestamp=\"{timestamp}\">{parts[0]}</dynamic-time></time>";
        }
    }
}
