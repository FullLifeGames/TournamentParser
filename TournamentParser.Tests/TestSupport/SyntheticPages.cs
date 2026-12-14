using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TournamentParser.Tests.TestSupport
{
    /// <summary>
    /// Builds minimal XenForo-shaped thread pages containing exactly the
    /// markers SmogonThreadScanner keys on, in Smogon's markup since 2026-12-14: line breaks only inside the text of a post.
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
            /// <summary>Names of the users who reacted to the post.</summary>
            public List<string> Reactions { get; set; } = new();
        }

        public static string ThreadPage(string title, IEnumerable<Post> posts, int totalPages = 1, bool locked = false, int currentPage = 1)
        {
            var sb = new StringBuilder();
            sb.Append($"<html> <div class=\"p-title \"><h1 class=\"p-title-value\">{title}</h1> </div> ");
            if (locked)
            {
                sb.Append("<dl class=\"blockStatus\"><dd class=\"blockStatus-message blockStatus-message--locked\"> Not open for further replies. </dd> </dl>");
            }
            if (totalPages > 1)
            {
                sb.Append("<nav class=\"pageNavWrapper pageNavWrapper--mixed\"> ");
                sb.Append(string.Join("  ", Enumerable.Range(1, totalPages)
                    .Select(p => $"<li class=\"pageNav-page{(p == currentPage ? " pageNav-page--current " : "")}\"><a href=\"/threads/x/page-{p}\">{p}</a></li>")));
                sb.Append(" </nav>");
            }
            foreach (var (post, index) in posts.Select((post, index) => (post, index)))
            {
                var id = post.PostId > 0 ? post.PostId : index + 1;
                var member = $"/forums/members/{post.Author.ToLower().Replace(" ", "-")}.{post.UserId}/";
                sb.Append($"  <article class=\"message js-post  \" id=\"js-post-{id}\" itemscope itemid=\"https://www.smogon.com/forums/posts/{id}/\"> <div class=\"message-inner\">");
                sb.Append($"<h4 class=\"message-name\"><member-tooltip user-id=\"{post.UserId}\"><a href=\"{member}\" class=\"username \" dir=\"auto\"><span itemprop=\"name\">{post.Author}</span></a></member-tooltip></h4>");
                sb.Append($"<header class=\"message-attribution message-attribution--split\"><ul>  <li class=\"u-concealed\"> <a href=\"/threads/x/post-{id}\" rel=\"nofollow\"> {TimeTag("u-dt", post.DateTitle)} </a> </li>  </ul></header>");
                sb.Append("<div class=\"message-content\">  <lightbox-group><quotable-text class=\"message-body\"> <div itemprop=\"text\">  <div class=\"bbWrapper\">");
                sb.Append(string.Join("<br />\n", post.BodyLines));
                sb.Append("</div>  </div> </quotable-text> </lightbox-group>    </div> <footer class=\"message-footer\"><a href=\"#\" role=\"button\">Copy quote</a> ");
                if (post.Reactions.Count > 0)
                {
                    sb.Append($"<div class=\"reactionsBar js-reactionsList is-active\"><span class=\"u-srOnly\">Reactions:</span><a class=\"reactionsBar-link\" href=\"/forums/posts/{id}/reactions\" rel=\"nofollow\">{string.Join(", ", post.Reactions.Select(name => $"<bdi>{name}</bdi>"))}</a> </div>");
                }
                sb.Append("</footer> </div> </article>");
            }
            sb.Append(" </html>");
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
