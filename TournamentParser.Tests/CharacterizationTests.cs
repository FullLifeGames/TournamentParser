using Newtonsoft.Json;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using TournamentParser.Core.Data;
using TournamentParser.Data;
using TournamentParser.Finalizer;
using TournamentParser.Tests.TestSupport;
using TournamentParser.ThreadCollector;
using TournamentParser.ThreadScanner;
using TournamentParser.Util;

namespace TournamentParser.Tests
{
    /// <summary>
    /// Offline characterization tests: they pin the current observable behavior of
    /// TournamentParser.Core so performance refactorings can be verified not to change it.
    /// </summary>
    [TestFixture]
    public class CharacterizationTests
    {
        private HttpClient _originalClient = null!;

        [SetUp]
        public void SetUp()
        {
            _originalClient = Common.HttpClient;
        }

        [TearDown]
        public void TearDown()
        {
            Common.HttpClient = _originalClient;
        }

        private static string Fixture(string name)
            => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", name));

        #region RegexUtil

        [Test]
        public void Regex_RemovesCommasAndSpaces_AndLowercases()
        {
            var util = new RegexUtil();
            Assert.That(util.Regex("Foo, Bar"), Is.EqualTo("foobar"));
            Assert.That(util.Regex(null), Is.EqualTo(""));
            Assert.That(util.Regex("  A B  C, ,d  "), Is.EqualTo("abcd"));
        }

        [Test]
        public void RegexWithSpace_RemovesCommas_KeepsSpaces_AndLowercases()
        {
            var util = new RegexUtil();
            Assert.That(util.RegexWithSpace("Foo, Bar"), Is.EqualTo("foo bar"));
            Assert.That(util.RegexWithSpace(null), Is.EqualTo(""));
        }

        [Test]
        public void RegexWithABC_CutsLastSpaceSegment_ThenStripsNonAlphanumeric()
        {
            var util = new RegexUtil();
            Assert.That(util.RegexWithABC("Tour Round 1"), Is.EqualTo("tourround"));
            Assert.That(util.RegexWithABC("Alpha!7"), Is.EqualTo("alpha7"));
            Assert.That(util.RegexWithABC(null), Is.EqualTo(""));
        }

        [Test]
        public void StripHTML_RemovesTags_Brackets_Parens_AndNarrowNoBreakSpace()
        {
            var util = new RegexUtil();
            Assert.That(util.StripHTML("<b>Alice</b> vs <b>Bob</b>"), Is.EqualTo("Alice vs Bob"));
            Assert.That(util.StripHTML("Alice [OU] (won) vs Bob"), Is.EqualTo("Alice   vs Bob"));
            Assert.That(util.StripHTML("Alice vs Bob"), Is.EqualTo("Alicevs Bob"));
            Assert.That(util.StripHTML("  spaced  "), Is.EqualTo("spaced"));
        }

        [Test]
        public void StripHTML_AppliesReplacementsSequentially_TagsBeforeBrackets()
        {
            // Guards the order-dependence of the four chained replaces: a single-pass
            // alternation regex would produce "c>" here instead of "[a".
            var util = new RegexUtil();
            Assert.That(util.StripHTML("[a<b]c>"), Is.EqualTo("[a"));
        }

        [Test]
        public void StripHTML_HandlesTagsInsideQuotedAttributeValues()
        {
            // XenForo user mentions embed the bold winner markup inside the attribute:
            // data-username="<b>TyCarter</b>". The tag regex must not stop at the ">"
            // of the embedded <b>, or a stray "> survives and corrupts the line.
            var util = new RegexUtil();
            Assert.That(
                util.StripHTML("<a data-username=\"<b>Ty</b>\"><b>Ty</b></a> won"),
                Is.EqualTo("Ty won"));
            Assert.That(
                util.StripHTML("<a data-username=\"Zerkas\">Zerkas</a>  vs  <a data-username=\"<b>TyCarter</b>\"><b>TyCarter</b></a><br />"),
                Is.EqualTo("Zerkas  vs  TyCarter"));
        }

        [Test]
        public void RemovePositions_StripsLeadingSeedNumbers()
        {
            var util = new RegexUtil();
            Assert.That(util.RemovePositions("1. Alice"), Is.EqualTo("Alice"));
            Assert.That(util.RemovePositions("12. Foo Bar"), Is.EqualTo("Foo Bar"));
            Assert.That(util.RemovePositions("Alice"), Is.EqualTo("Alice"));
        }

        [Test]
        public void RemoveNumberReplays_StripsScoreSuffixes()
        {
            var util = new RegexUtil();
            Assert.That(util.RemoveNumberReplays("Alice - 1 | 2"), Is.EqualTo("Alice"));
            Assert.That(util.RemoveNumberReplays("Alice - 3"), Is.EqualTo("Alice"));
            Assert.That(util.RemoveNumberReplays("Alice"), Is.EqualTo("Alice"));
        }

        [Test]
        public void RemoveReactions_CutsReactionsBlock()
        {
            var util = new RegexUtil();
            Assert.That(util.RemoveReactions("great game\nreactions:\nlike x3"), Is.EqualTo("great game"));
            Assert.That(util.RemoveReactions("no reactions here"), Is.EqualTo("no reactions here"));
        }

        #endregion

        #region Scanner on synthetic pages

        private const string SyntheticThreadUrl = "https://www.smogon.com/forums/threads/test-tour-round-1.4242/";

        private static string BuildSyntheticPage() => SyntheticPages.ThreadPage("Test Tour - Round 1", BuildSyntheticPosts());

        private static List<SyntheticPages.Post> BuildSyntheticPosts()
        {
            return new List<SyntheticPages.Post>
            {
                new SyntheticPages.Post
                {
                    Author = "TourHost",
                    UserId = 900,
                    DateTitle = "Mar 22, 2021 at 12:15 AM",
                    BodyLines = new List<string>
                    {
                        "<b>Alice</b> vs. Bob",
                        "<a href=\"https://replay.pokemonshowdown.com/gen8ou-1111\">game 1</a>",
                        "Alice vs. Carol",
                    },
                },
                new SyntheticPages.Post
                {
                    Author = "Alice",
                    UserId = 901,
                    DateTitle = "Mar 23, 2021 at 5:30 PM",
                    BodyLines = new List<string>
                    {
                        "i beat Bob easily today",
                        "<a href=\"https://replay.pokemonshowdown.com/gen8ou-2222\">win</a>",
                    },
                },
            };
        }

        private static SmogonThreadScanner ScanSyntheticThread(out FakeHttpMessageHandler fake)
        {
            fake = new FakeHttpMessageHandler();
            fake.Map(SyntheticThreadUrl, BuildSyntheticPage());
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(SyntheticThreadUrl, CancellationToken.None).Result;
            Assert.That(result, Is.Not.Null, "synthetic scan must not fail");
            return scanner;
        }

        [Test]
        public void SyntheticScan_CreatesUsersAndMatchesFromVsLines()
        {
            var scanner = ScanSyntheticThread(out _);

            Assert.That(scanner.NameUserTranslation.Keys,
                Is.EquivalentTo(new[] { "alice", "bob", "carol", "tourhost" }));

            var alice = scanner.NameUserTranslation["alice"];
            Assert.That(alice.NormalName, Is.EqualTo("Alice"));
            Assert.That(alice.Id, Is.EqualTo(901));
            Assert.That(alice.ProfileLink, Is.EqualTo("/forums/members/alice.901/"));

            var host = scanner.NameUserTranslation["tourhost"];
            Assert.That(host.Matches, Is.Empty);
            Assert.That(host.Id, Is.EqualTo(900));
        }

        [Test]
        public void SyntheticScan_PinsMatchDetails_WinnerReplaysAndDates()
        {
            var scanner = ScanSyntheticThread(out _);
            var alice = scanner.NameUserTranslation["alice"];

            // Post 1: two announced matches; post 2: replay post creates one extra match.
            Assert.That(alice.Matches.Count, Is.EqualTo(3));

            var vsBob = alice.Matches.Single(m => m.SecondUser == "bob" && m.Winner != null);
            Assert.That(vsBob.FirstUser, Is.EqualTo("alice"));
            Assert.That(vsBob.Winner, Is.EqualTo("alice"));
            Assert.That(vsBob.Finished, Is.True);
            Assert.That(vsBob.Replays, Is.EqualTo(new[] { "https://replay.pokemonshowdown.com/gen8ou-1111" }));
            Assert.That(vsBob.PostDate, Is.EqualTo(new DateTime(2021, 3, 22, 0, 15, 0)));
            Assert.That(vsBob.Thread!.Name, Is.EqualTo("Test Tour - Round 1"));
            Assert.That(vsBob.Thread.Id, Is.EqualTo("4242"));

            var vsCarol = alice.Matches.Single(m => m.SecondUser == "carol");
            Assert.That(vsCarol.Winner, Is.Null);
            Assert.That(vsCarol.Replays, Is.Empty);

            // Post 2 by Alice mentions Bob and carries a replay: a new finished match is created.
            var replayMatch = alice.Matches.Single(m => m.SecondUser == "bob" && m.Winner == null);
            Assert.That(replayMatch.FirstUser, Is.EqualTo("alice"));
            Assert.That(replayMatch.Finished, Is.True);
            Assert.That(replayMatch.Replays, Is.EqualTo(new[] { "https://replay.pokemonshowdown.com/gen8ou-2222" }));
            Assert.That(replayMatch.PostDate, Is.EqualTo(new DateTime(2021, 3, 23, 17, 30, 0)));

            var bob = scanner.NameUserTranslation["bob"];
            Assert.That(bob.Matches.Count, Is.EqualTo(2));
            Assert.That(bob.Matches.Select(m => m), Does.Contain(replayMatch));
        }

        /// <summary>
        /// Scans a thread whose first post pairs Alice with each of <paramref name="opponents"/>, followed by one post of Alice per
        /// entry of <paramref name="replayPosts"/>, each with a replay. Alice has more than one pairing and her posts do not name
        /// her, so every replay post becomes a new match against a user the post mentions. Returns that user per post.
        /// </summary>
        private static List<string?> OpponentsOfReplayPosts(string[] opponents, params string[] replayPosts)
        {
            const string url = "https://www.smogon.com/forums/threads/replay-tour.4343/";
            var posts = new List<SyntheticPages.Post>
            {
                new() { Author = "TourHost", UserId = 900, BodyLines = opponents.Select(o => "Alice vs. " + o).ToList() },
            };
            for (var i = 0; i < replayPosts.Length; i++)
            {
                posts.Add(new SyntheticPages.Post
                {
                    Author = "Alice",
                    UserId = 901,
                    BodyLines = { replayPosts[i], $"<a href=\"https://replay.pokemonshowdown.com/gen9ou-{i + 2}\">replay</a>" },
                });
            }
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, SyntheticPages.ThreadPage("Replay Tour", posts));
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(url, CancellationToken.None).Result, Is.Not.Null);
            var alice = scanner.NameUserTranslation["alice"];
            return Enumerable.Range(0, replayPosts.Length)
                .Select(i => alice.Matches.Single(m => m.Replays.Contains($"https://replay.pokemonshowdown.com/gen9ou-{i + 2}")).SecondUser)
                .ToList();
        }

        [Test]
        public void ReplayPostOutsideThePairings_OpponentIsTheUserNamedFirst_TheLongerNameOnTheSamePosition()
        {
            var opponents = OpponentsOfReplayPosts(["Bob", "Bobby", "Carol"],
                "gg to Carol, then Bob today",
                "lost to Bobby and Bob today",
                "lost to Bob and Bobby today");

            // In the second post "bob" is first found at the start of "bobby", the same position, so the longer name wins
            Assert.That(opponents, Is.EqualTo(new[] { "carol", "bobby", "bob" }));
        }

        [Test]
        public void ReplayPostOutsideThePairings_FindsAnOpponentByTheNameWithSpaces()
        {
            var opponents = OpponentsOfReplayPosts(["Ash Ketchum", "Carol"],
                "gg Ash Ketchum, well played",
                "beat Carol, then Ash Ketchum today");

            // Named only with its space, "ashketchum" is not found in the post (position -1) and so comes before "carol"
            Assert.That(opponents, Is.EqualTo(new[] { "ashketchum", "ashketchum" }));
        }

        [Test]
        public void ReplayPostOutsideThePairings_AUserWithoutANameIsNoOpponent()
        {
            // "Alice vs. ," makes a user with an empty name; the page has two spaces between its tags.
            var opponents = OpponentsOfReplayPosts(["Bob", "Carol", ","],
                "won vs Bob ggs",
                "won, gg");

            Assert.That(opponents, Is.EqualTo(new[] { "bob", null }));
        }

        [Test]
        public void ReplayPostOutsideThePairings_ThoseWhoReactedToThePostAreNoOpponents()
        {
            const string url = "https://www.smogon.com/forums/threads/reaction-tour.4545/";
            var posts = new List<SyntheticPages.Post>
            {
                new() { Author = "TourHost", UserId = 900, BodyLines = { "Alice vs. Bob", "Alice vs. Carol" } },
                new()
                {
                    Author = "Alice",
                    UserId = 901,
                    BodyLines = { "won, gg", "<a href=\"https://replay.pokemonshowdown.com/gen9ou-2\">replay</a>" },
                    Reactions = { "Dave", "Carol", "Bob" },
                },
            };
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, SyntheticPages.ThreadPage("Reaction Tour", posts));
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(url, CancellationToken.None).Result, Is.Not.Null);

            var game = scanner.NameUserTranslation["alice"].Matches.Single(m => m.Replays.Count > 0);
            Assert.That(game.SecondUser, Is.Null);
        }

        [Test]
        public void ReplayThread_ThePreviewInThePageHeadHoldsNoPairings()
        {
            const string url = "https://www.smogon.com/forums/threads/tour-replays.4747/";
            var page = SyntheticPages.ThreadPage("Tour - Replays",
                [new() { Author = "TourHost", UserId = 900, BodyLines = { "Ann vs Bob", "Cat vs Dan", "Eve vs Fay" } }]);
            page = page.Replace("<html>", "<html> <meta name=\"description\" content=\"Ann vs Bob\nCat vs Dan\nEve vs...\" />");
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, page);
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(url, CancellationToken.None).Result, Is.Not.Null);

            Assert.That(scanner.NameUserTranslation.Keys, Is.EquivalentTo(new[] { "ann", "bob", "cat", "dan", "eve", "fay", "tourhost" }));
            Assert.That(scanner.Users.SelectMany(user => user.Matches).Select(match => match.PostDate),
                Is.EqualTo(Enumerable.Repeat(new DateTime(2021, 3, 22, 0, 15, 0), 6)));
        }

        [Test]
        public void PairingsWithoutALineBreakBetweenThem_AreAllFound()
        {
            var page = SyntheticPages.ThreadPage("Tour", [new() { Author = "TourHost", UserId = 900, BodyLines = { "Ann vs Bob", "Cat vs Dan" } }]);
            Assert.That(page, Does.Contain("Ann vs Bob<br />\nCat vs Dan</div>  </div> </quotable-text>"));
            var fake = new FakeHttpMessageHandler();
            fake.Map(SyntheticThreadUrl, page.Replace("<br />\n", "<br />"));
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(SyntheticThreadUrl, CancellationToken.None).Result, Is.Not.Null);

            Assert.That(scanner.NameUserTranslation.Keys, Is.EquivalentTo(new[] { "ann", "bob", "cat", "dan", "tourhost" }));
        }

        /// <summary>
        /// The final of SCL VI (thread 3791358): the first post lists "vk vs SoulWind" twice, with the results and again in the
        /// template for predictions, and vk's replay post names no one but a word that is also a user ("OVER"). The pairing is
        /// one, so the replay is a game of it.
        /// </summary>
        [Test]
        public void ReplayPostOfAPlayerPairedTwiceWithTheSameOpponent_IsAGameOfThatPairing()
        {
            const string url = "https://www.smogon.com/forums/threads/scl-vi-finals.4444/";
            const string replay = "https://replay.pokemonshowdown.com/smogtours-gen9ou-995238";
            var posts = new List<SyntheticPages.Post>
            {
                new()
                {
                    Author = "TourHost",
                    UserId = 900,
                    BodyLines = { "SV OU: <b>vk</b> vs SoulWind", "SV UU: Carol vs <b>Dave</b>", "Predictions Format", "SV OU: vk vs SoulWind", "SV UU: Carol vs Dave" },
                },
                new() { Author = "Over", UserId = 902, BodyLines = { "good luck to both teams" } },
                new()
                {
                    Author = "vk",
                    UserId = 901,
                    BodyLines = { "Won gg", $"<a href=\"{replay}?p2\">{replay}?p2</a>", "GOO FOXES THIS ISN'T OVER YET" },
                },
            };
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, SyntheticPages.ThreadPage("Smogon Champions League VI - Finals", posts));
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(url, CancellationToken.None).Result, Is.Not.Null);

            var game = scanner.NameUserTranslation["vk"].Matches.Single(m => m.Replays.Contains(replay + "?p2"));
            Assert.That(new[] { game.FirstUser, game.SecondUser }, Is.EquivalentTo(new[] { "vk", "soulwind" }));
            Assert.That(scanner.NameUserTranslation["over"].Matches, Is.Empty);
        }

        [Test]
        public void SyntheticScan_TopicAnalyzeResult_PinsPagesLinksAndLastPost()
        {
            var fake = new FakeHttpMessageHandler();
            fake.Map(SyntheticThreadUrl, BuildSyntheticPage());
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(SyntheticThreadUrl, CancellationToken.None).Result!;

            Assert.That(result.NumberOfPages, Is.EqualTo(1));
            Assert.That(result.CollectedLinks, Has.Count.EqualTo(1));
            Assert.That(result.LastPost, Is.EqualTo(new DateTime(2021, 3, 23, 17, 30, 0)));
            // Page 1 without suffix: ".../page-1" answers with a redirect, which costs a second request.
            Assert.That(fake.Requests, Is.EqualTo(new[] { SyntheticThreadUrl }));
        }

        [Test]
        public void SyntheticRescanFromCollectedLinks_ReproducesFreshScanState()
        {
            var scanner = ScanSyntheticThread(out var fake);
            var freshResult = new SmogonThreadScanner();
            Common.HttpClient = new HttpClient(fake);
            var analyzeResult = freshResult.AnalyzeTopic(SyntheticThreadUrl, CancellationToken.None).Result!;

            var rescanScanner = new SmogonThreadScanner();
            rescanScanner.AnalyzeTopic(SyntheticThreadUrl, analyzeResult.CollectedLinks, CancellationToken.None).Wait();

            Assert.That(rescanScanner.NameUserTranslation.Keys,
                Is.EquivalentTo(scanner.NameUserTranslation.Keys));
            Assert.That(rescanScanner.NameUserTranslation["alice"].Matches.Count,
                Is.EqualTo(scanner.NameUserTranslation["alice"].Matches.Count));
            Assert.That(rescanScanner.NameUserTranslation["bob"].Matches.Count,
                Is.EqualTo(scanner.NameUserTranslation["bob"].Matches.Count));
        }

        [Test]
        public void ScanThreads_WithoutCache_ScansViaHttp()
        {
            var fake = new FakeHttpMessageHandler();
            fake.Map(SyntheticThreadUrl, BuildSyntheticPage());
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            scanner.ScanThreads(new Dictionary<string, List<string>>
            {
                { "forum", new List<string> { SyntheticThreadUrl } },
            }).Wait();

            Assert.That(scanner.NameUserTranslation.Keys,
                Is.EquivalentTo(new[] { "alice", "bob", "carol", "tourhost" }));
        }

        [Test]
        public void ScanThreads_WithCrawlState_ParsesStoredPagesWithoutRequests()
        {
            var forum = new FakeForum();
            var section = new FakeForum.Forum { Title = "Tournaments", Path = "/forums/forums/tournaments.34/" };
            forum.Sections.Add(section);
            section.Threads.Add(new FakeForum.Thread
            {
                Id = 4242,
                Slug = "test-tour-round-1",
                Title = "Test Tour - Round 1",
                Pages = { BuildSyntheticPosts() },
            });
            var fake = new FakeHttpMessageHandler();
            forum.Serve(fake);
            var cache = new InMemoryDistributedCache();
            var threads = new SmogonThreadCollector(cache, new CollectorOptions { HttpClient = new HttpClient(fake) })
                .GetGeneralThreadsForForums("Tournaments").Result;

            var offlineFake = new FakeHttpMessageHandler();
            Common.HttpClient = new HttpClient(offlineFake);
            var scanner = new SmogonThreadScanner(cache);
            scanner.ScanThreads(threads).Wait();

            Assert.That(offlineFake.Requests, Is.Empty);
            Assert.That(scanner.NameUserTranslation.Keys,
                Is.EquivalentTo(new[] { "alice", "bob", "carol", "tourhost" }));
            Assert.That(scanner.NameUserTranslation["alice"].Matches.Count, Is.EqualTo(3));
        }

        [Test]
        public void ScanThreads_ThreadUnknownToTheCrawlState_IsReadFromSmogon()
        {
            var fake = new FakeHttpMessageHandler();
            fake.Map(SyntheticThreadUrl, BuildSyntheticPage());
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner(new InMemoryDistributedCache());
            scanner.ScanThreads(new Dictionary<string, List<string>>
            {
                { "forum", new List<string> { SyntheticThreadUrl } },
            }).Wait();

            Assert.That(fake.Requests, Is.EqualTo(new[] { SyntheticThreadUrl }));
            Assert.That(scanner.NameUserTranslation.Keys,
                Is.EquivalentTo(new[] { "alice", "bob", "carol", "tourhost" }));
        }

        [Test]
        public void AnalyzeTopic_BotCheckInsteadOfThreadPage_ReturnsNull()
        {
            var fake = new FakeHttpMessageHandler();
            fake.Map(SyntheticThreadUrl, "<html><body><p id=\"m\">Checking your browser...</p><script>document.cookie = \"xf_smogon_gate=1\"</script></body></html>");
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(SyntheticThreadUrl, CancellationToken.None).Result, Is.Null);
            Assert.That(scanner.NameUserTranslation, Is.Empty);
        }

        [Test]
        public void SyntheticMultiPageScan_ProcessesPagesInOrder()
        {
            const string url = "https://www.smogon.com/forums/threads/multi-page.777/";
            var page1 = SyntheticPages.ThreadPage("Multi Page Tour", new[]
            {
                new SyntheticPages.Post
                {
                    Author = "HostOne",
                    UserId = 800,
                    DateTitle = "Jan 1, 2021 at 1:00 PM",
                    BodyLines = new List<string> { "Dave vs. Erin" },
                },
            }, totalPages: 3);
            var page2 = SyntheticPages.ThreadPage("Multi Page Tour", new[]
            {
                new SyntheticPages.Post
                {
                    Author = "HostOne",
                    UserId = 800,
                    DateTitle = "Jan 2, 2021 at 1:00 PM",
                    BodyLines = new List<string> { "Frank vs. Grace" },
                },
            }, totalPages: 3);
            var page3 = SyntheticPages.ThreadPage("Multi Page Tour", new[]
            {
                new SyntheticPages.Post
                {
                    Author = "HostOne",
                    UserId = 800,
                    DateTitle = "Jan 3, 2021 at 1:00 PM",
                    BodyLines = new List<string> { "Heidi vs. Ivan" },
                },
            }, totalPages: 3);

            var fake = new FakeHttpMessageHandler();
            fake.Map(url, page1);
            fake.Map(url + "page-2", page2);
            fake.Map(url + "page-3", page3);
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(url, CancellationToken.None).Result!;

            Assert.That(result.NumberOfPages, Is.EqualTo(3));
            Assert.That(result.CollectedLinks, Has.Count.EqualTo(3));
            Assert.That(result.LastPost, Is.EqualTo(new DateTime(2021, 1, 3, 13, 0, 0)));
            // Page order must be preserved in the collected output (used for cached re-scans).
            Assert.That(result.CollectedLinks[0], Does.Contain("Dave vs. Erin"));
            Assert.That(result.CollectedLinks[1], Does.Contain("Frank vs. Grace"));
            Assert.That(result.CollectedLinks[2], Does.Contain("Heidi vs. Ivan"));
            // One page after the other: all pages live on one host.
            Assert.That(fake.Requests, Is.EqualTo(new[] { url, url + "page-2", url + "page-3" }));

            // Post numbers: only posts 1-2 create matches from vs-lines; on later pages
            // PostNumber continues at (page-1)*25, so their vs-lines create no users/matches.
            Assert.That(scanner.NameUserTranslation.Keys, Is.EquivalentTo(
                new[] { "dave", "erin", "hostone" }));
            Assert.That(scanner.NameUserTranslation["dave"].Matches.Count, Is.EqualTo(1));
            Assert.That(scanner.NameUserTranslation["erin"].Matches.Count, Is.EqualTo(1));
        }

        #endregion

        #region Scanner on real fixture pages

        private const string FixtureThreadUrl = "https://www.smogon.com/forums/threads/official-smogon-tournament-xvii-finals-won-by-empo.3680402/";

        private static SmogonThreadScanner ScanFixtureThread(out FakeHttpMessageHandler fake, out TopicAnalyzeResult result)
        {
            fake = new FakeHttpMessageHandler();
            for (var page = 1; page <= 5; page++)
            {
                fake.Map(page == 1 ? FixtureThreadUrl : FixtureThreadUrl + "page-" + page, Fixture($"ost-xvii-finals-page-{page}.html"));
            }
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            result = scanner.AnalyzeTopic(FixtureThreadUrl, CancellationToken.None).Result!;
            Assert.That(result, Is.Not.Null, "fixture scan must not fail");
            return scanner;
        }

        [Test]
        public void FixtureScan_PinsOverallShape()
        {
            var scanner = ScanFixtureThread(out var fake, out var result);

            Assert.That(result.NumberOfPages, Is.EqualTo(5));
            Assert.That(result.CollectedLinks, Has.Count.EqualTo(5));
            Assert.That(fake.Requests, Is.EqualTo(
                Enumerable.Range(1, 5).Select(p => p == 1 ? FixtureThreadUrl : FixtureThreadUrl + "page-" + p)));

            var playingUsers = scanner.Users.Where(user => !user.Matches.IsEmpty).ToList();
            Assert.That(playingUsers.Count, Is.EqualTo(2));
            Assert.That(playingUsers.Select(u => u.Name), Is.EquivalentTo(new[] { "empo", "lord_enz" }));

            var match = playingUsers.First(u => u.Name == "empo").Matches.First();
            Assert.That(match.Replays.Count, Is.EqualTo(3));
        }

        [Test]
        public void FixtureScan_ParsesPostDatesFromModernTimeMarkup()
        {
            // Current XenForo pages have no data-date-string attribute; the post date must
            // be read from the <time> tag's title attribute.
            ScanFixtureThread(out _, out var result);
            Assert.That(result.LastPost, Is.EqualTo(new DateTime(2021, 3, 31, 19, 51, 0)));
        }

        [Test]
        public void FixtureRescanFromCollectedLinks_ReproducesFreshScanState()
        {
            var scanner = ScanFixtureThread(out _, out var result);

            var rescanScanner = new SmogonThreadScanner();
            rescanScanner.AnalyzeTopic(FixtureThreadUrl, result.CollectedLinks, CancellationToken.None).Wait();

            Assert.That(rescanScanner.NameUserTranslation.Keys,
                Is.EquivalentTo(scanner.NameUserTranslation.Keys));
            foreach (var (name, user) in scanner.NameUserTranslation)
            {
                var rescanUser = rescanScanner.NameUserTranslation[name];
                Assert.That(rescanUser.Matches.Count, Is.EqualTo(user.Matches.Count), $"match count for {name}");
                Assert.That(
                    rescanUser.Matches.Sum(m => m.Replays.Count),
                    Is.EqualTo(user.Matches.Sum(m => m.Replays.Count)),
                    $"replay count for {name}");
            }
        }

        [Test]
        [TestCase(false, false, TestName = "OltFixtureScan_JsonLdTextBlockDoesNotCreateGarbageUsers")]
        [TestCase(true, false, TestName = "OltFixtureScan_OneLineJsonLdBlockIsSkipped")]
        [TestCase(true, true, TestName = "OltFixtureScan_JsonLdBlockOnALineWithOtherTagsIsSkipped")]
        public void OltFixtureScan_JsonLdTextBlockDoesNotCreateGarbageUsers(bool oneLine, bool withOtherTags)
        {
            // XenForo's JSON-LD block now exposes the first post as a one-line "text": "..."
            // field (formerly "articleBody"); it contains "x vs y" content and must not be
            // parsed as a match line. Since 2026-11-24 the whole block is one line.
            const string url = "https://www.smogon.com/forums/threads/smogons-official-ladder-tournament-v-replay-thread.3640819/";
            var page = Fixture("olt-v-replay-page-1.html");
            if (oneLine)
            {
                page = Regex.Replace(page, "(?<=application/ld\\+json\">\\s*)\\{[\\s\\S]*?\\}(?=\\s*</script>)", block => Regex.Replace(block.Value, "\\r?\\n\\s*", ""));
                Assert.That(page, Does.Contain("{\"@context\""));
            }
            if (withOtherTags)
            {
                page = WithoutLineBreaks(page, " ");
                Assert.That(page, Does.Contain("> <script type=\"application/ld+json\"> {\"@context\""));
            }
            Assert.That(SmogonThreadScanner.ExtractImportantLines(url, 1, SmogonPages.BreakLines(page)), Does.Not.Contain("schema.org"), "stored lines");
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, page);
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(url, CancellationToken.None).Result;
            Assert.That(result, Is.Not.Null);

            var playingUsers = scanner.Users.Where(user => !user.Matches.IsEmpty).ToList();
            Assert.That(playingUsers.Select(u => u.Name), Has.None.Contains("\n"),
                "JSON-LD text block was parsed as a match line");
            // 35, not 36: "Ojama vs Zuchtrest - 1 | 2 | 3&#8203;" used to spawn a duplicate
            // "zuchtrest&#8203;" user; since scores after " - " are cut from names, the finals
            // match belongs to the real "zuchtrest".
            Assert.That(playingUsers, Has.Count.EqualTo(35));
            Assert.That(playingUsers.Select(u => u.Name), Does.Contain("zuchtrest"));
            Assert.That(playingUsers.Select(u => u.Name), Does.Not.Contain("zuchtrest&#8203;"));
            Assert.That(playingUsers, Has.All.Matches<User>(u => u.Matches.Any(m => m.Replays.Count > 0)),
                "every real OLT participant has at least one replay");
        }

        [Test]
        public void RetroCupFixture_PredictionCommentaryDoesNotCreateGarbageUsers()
        {
            // Post 1 contains prediction paragraphs like
            // "Zokuru vs Vani - this is an intetesting one, ..." on a single line; the text
            // after the dash is commentary, not part of the second user's name.
            var scanner = new SmogonThreadScanner();
            scanner.AnalyzeTopic(
                "https://www.smogon.com/forums/threads/retro-cup-of-pokemon-2025-quarterfinals-tiebreaker-at-46.3772101/",
                new List<string> { Fixture("retro-cup-2025-qf-tiebreaker-page-1.html") },
                CancellationToken.None).Wait();

            Assert.That(scanner.NameUserTranslation.Keys.Select(k => k.Length).Max(),
                Is.LessThanOrEqualTo(50), "no user name may exceed the forum's username limit");
            Assert.That(scanner.NameUserTranslation, Does.ContainKey("zokuru"));
            Assert.That(scanner.NameUserTranslation, Does.ContainKey("vani"));
            Assert.That(scanner.NameUserTranslation["vani"].Matches
                .Any(m => m.FirstUser == "zokuru" || m.SecondUser == "zokuru"),
                Is.True, "the pairing itself must still be recognized");
        }

        [Test]
        public void SyntheticScan_OverlongVsLineCreatesNoUsers()
        {
            const string url = "https://www.smogon.com/forums/threads/cap-test.5555/";
            var page = SyntheticPages.ThreadPage("Cap Test Tour", new[]
            {
                new SyntheticPages.Post
                {
                    Author = "Host",
                    UserId = 700,
                    DateTitle = "Jan 1, 2021 at 1:00 PM",
                    BodyLines = new List<string>
                    {
                        "Alice vs " + new string('x', 120),
                    },
                },
            });
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, page);
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            scanner.AnalyzeTopic(url, CancellationToken.None).Wait();

            Assert.That(scanner.NameUserTranslation.Keys, Is.EquivalentTo(new[] { "host" }));
        }

        [Test]
        public void SyntheticScan_ScoreSuffixAfterDashIsNotPartOfTheName()
        {
            const string url = "https://www.smogon.com/forums/threads/score-test.6666/";
            var page = SyntheticPages.ThreadPage("Score Test Tour", new[]
            {
                new SyntheticPages.Post
                {
                    Author = "Host",
                    UserId = 700,
                    DateTitle = "Jan 1, 2021 at 1:00 PM",
                    BodyLines = new List<string>
                    {
                        "Karl vs. Lena - 2-0",
                    },
                },
            });
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, page);
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            scanner.AnalyzeTopic(url, CancellationToken.None).Wait();

            Assert.That(scanner.NameUserTranslation.Keys, Is.EquivalentTo(new[] { "karl", "lena", "host" }));
        }

        [Test]
        public void UuOpenFixtureScan_ParsesPairingsWithBoldedWinners()
        {
            // Pairing lines mark the winner in <b> tags that XenForo also embeds inside
            // the mention's data-username attribute; those matches must still parse.
            const string url = "https://www.smogon.com/forums/threads/the-uu-open-xii-round-2-replays-mandatory-no-exceptions.3721437/";
            var fake = new FakeHttpMessageHandler();
            for (var page = 1; page <= 5; page++)
            {
                fake.Map(page == 1 ? url : url + "page-" + page, Fixture($"uu-open-xii-r2-page-{page}.html"));
            }
            Common.HttpClient = new HttpClient(fake);

            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(url, CancellationToken.None).Result;
            Assert.That(result, Is.Not.Null);

            // Zerkas vs TyCarter with TyCarter bolded as the winner.
            Assert.That(scanner.NameUserTranslation, Does.ContainKey("tycarter"));
            var tyCarter = scanner.NameUserTranslation["tycarter"];
            Assert.That(tyCarter.Matches, Is.Not.Empty);
            var pairing = tyCarter.Matches.Single(m => m.FirstUser == "zerkas" || m.SecondUser == "zerkas");
            Assert.That(pairing.Winner, Is.EqualTo("tycarter"));

            var playingUsers = scanner.Users.Where(user => !user.Matches.IsEmpty).ToList();
            Assert.That(playingUsers.Count(u => u.Matches.Any(m => m.Replays.Count > 0)),
                Is.GreaterThan(100));
        }

        private const string UuOpenUrl = "https://www.smogon.com/forums/threads/the-uu-open-xii-round-2-replays-mandatory-no-exceptions.3721437/";

        /// <summary>The UU Open XII round 2 as saved on 2023-05-15 (posts open with "message message--post") and on 2026-11-14.</summary>
        private static IList<string> UuOpenPages(bool markupOf20261114) => Enumerable.Range(1, 5)
            .Select(page => Fixture(markupOf20261114 ? $"uu-open-xii-r2-2026-11-14-page-{page}.html" : $"uu-open-xii-r2-page-{page}.html"))
            .ToList();

        /// <summary>Every user with id, profile link and matches.</summary>
        private static List<string> ScanSummary(SmogonThreadScanner scanner) => scanner.NameUserTranslation
            .OrderBy(kv => kv.Key)
            .Select(kv => $"{kv.Key} #{kv.Value.Id} {kv.Value.ProfileLink}: " + string.Join(" | ", kv.Value.Matches
                .Select(m => $"{m.FirstUser} vs {m.SecondUser} w={m.Winner} f={m.Finished} r={string.Join(",", m.Replays.OrderBy(r => r))} t={m.Thread?.Name}")
                .OrderBy(match => match)))
            .ToList();

        private static SmogonThreadScanner ScanUuOpen(IList<string> pages)
        {
            var fake = new FakeHttpMessageHandler();
            for (var page = 1; page <= pages.Count; page++)
            {
                fake.Map(SmogonPages.PageUrl(UuOpenUrl, page), pages[page - 1]);
            }
            Common.HttpClient = new HttpClient(fake);
            var scanner = new SmogonThreadScanner();
            Assert.That(scanner.AnalyzeTopic(UuOpenUrl, CancellationToken.None).Result, Is.Not.Null, "the scan must not fail");
            return scanner;
        }

        private static SmogonThreadScanner ScanStored(IList<string> storedPages)
        {
            var scanner = new SmogonThreadScanner();
            scanner.AnalyzeTopic(UuOpenUrl, storedPages, CancellationToken.None).Wait();
            return scanner;
        }

        [Test]
        public void UuOpenFixture_MarkupOf20261114_GivesTheSameUsersAndMatches()
        {
            // Since Nov 14, 2026 posts open with <article class="message js-post ...">; the thread is the same.
            var before = ScanSummary(ScanUuOpen(UuOpenPages(markupOf20261114: false)));

            var now = ScanSummary(ScanUuOpen(UuOpenPages(markupOf20261114: true)));

            Assert.That(before.Count(line => !line.EndsWith(": ")), Is.GreaterThan(100), "users with matches");
            Assert.That(now, Is.EqualTo(before));
        }

        [Test]
        public void StoredPagesOfBothMarkups_GiveTheSameMatchesAsPagesOfOne()
        {
            // A thread stored before Nov 14, 2026 gets its later pages in the new markup.
            var old = UuOpenPages(markupOf20261114: false);
            var now = UuOpenPages(markupOf20261114: true);
            var storedOld = old.Select((html, i) => SmogonThreadScanner.ExtractImportantLines(UuOpenUrl, i + 1, html)).ToList();
            var storedMixed = Enumerable.Range(0, 5)
                .Select(i => SmogonThreadScanner.ExtractImportantLines(UuOpenUrl, i + 1, i < 3 ? old[i] : now[i]))
                .ToList();

            Assert.That(storedMixed, Has.All.Matches<string>(SmogonPages.IsUsableStoredPage), "stored pages of both markups are usable");
            Assert.That(ScanSummary(ScanStored(storedMixed)), Is.EqualTo(ScanSummary(ScanStored(storedOld))));
        }

        /// <summary>A page of an older markup as Smogon sends it since 2026-12-14: no line breaks outside the text of the posts.</summary>
        private static string WithoutLineBreaks(string html, string betweenTags)
        {
            html = Regex.Replace(html, "<article class=\"message-body js-selectToQuote\">(.*?)<div class=\"js-selectToQuoteEnd\">&nbsp;</div>\\s*</article>",
                "<quotable-text class=\"message-body\">$1</quotable-text>", RegexOptions.Singleline);
            html = Regex.Replace(html, "\\sdata-author=\"[^\"]*\"", "");
            html = Regex.Replace(html, "<h4 class=\"message-name\"><a href=\"([^\"]*)\"([^>]*?) data-user-id=\"(\\d+)\"[^>]*>(.*?)</a></h4>",
                "<h4 class=\"message-name\"><member-tooltip user-id=\"$3\"><a href=\"$1\"$2>$4</a></member-tooltip></h4>");
            var parts = Regex.Split(html, "(<div class=\"bbWrapper\">.*?</div>)(?=\\s*</div>\\s*</quotable-text>)", RegexOptions.Singleline);
            return string.Concat(parts.Select((part, i) => i % 2 == 1 ? part
                : Regex.Replace(Regex.Replace(part, ">\\s+<", ">" + betweenTags + "<"), "\\s*\\n\\s*", " ")));
        }

        [TestCase(" ")]
        [TestCase("")]
        public void UuOpenFixture_WithoutLineBreaksBetweenTheTags_GivesTheSameUsersAndMatches(string betweenTags)
        {
            var pages = UuOpenPages(markupOf20261114: true);
            var before = ScanSummary(ScanUuOpen(pages));
            var sent = pages.Select(page => WithoutLineBreaks(page, betweenTags)).ToList();

            Assert.That(sent, Has.All.Contains("</article>" + betweenTags + "<article class=\"message js-post"), "two posts on one line");
            Assert.That(ScanSummary(ScanUuOpen(sent)), Is.EqualTo(before));
        }

        [Test]
        public void ThreadPageOf20261214_GivesThePairingAndItsReplays()
        {
            // Posts 1, 2 and 85 of the thread, shortened, with the page's JSON-LD block, which holds the text of post 1.
            var fake = new FakeHttpMessageHandler();
            fake.Map(FixtureThreadUrl, Fixture("ost-xvii-finals-2026-12-14-excerpt.html"));
            Common.HttpClient = new HttpClient(fake);
            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(FixtureThreadUrl, CancellationToken.None).Result!;
            var stored = new SmogonThreadScanner();
            stored.AnalyzeTopic(FixtureThreadUrl, result.CollectedLinks, CancellationToken.None).Wait();

            Assert.That(result.LastPost, Is.EqualTo(new DateTime(2021, 3, 28, 5, 58, 0)));
            var full = ScanSummary(ScanFixtureThread(out _, out _));
            foreach (var users in new[] { ScanSummary(scanner), ScanSummary(stored) })
            {
                Assert.That(users.Select(user => user[..user.IndexOf(' ')]), Is.EqualTo(new[] { "boat", "empo", "helpinghans", "lord_enz" }));
                // Lord_Enz's own posts, which hold the id, are not in the excerpt.
                Assert.That(users.Take(3), Is.SubsetOf(full), "the same users and matches as from the whole thread");
            }
            Assert.That(result.CollectedLinks[0], Does.Not.Contain("\"@context\"").And.Not.Contain("reactionsBar-link"));
        }

        [Test]
        public void ThreadPageOf20261218_ReadsPostDatesWithoutTitles()
        {
            // Posts 1, 2 and 25 of the page, shortened. Post 25 is from 23:00:31 UTC and was edited at 23:01:33.
            const string url = "https://www.smogon.com/forums/threads/smogon-premier-league-xviii-commencement-thread.3792422/";
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, Fixture("spl-xviii-commencement-2026-12-18-excerpt.html"));
            Common.HttpClient = new HttpClient(fake);

            var result = new SmogonThreadScanner().AnalyzeTopic(url, CancellationToken.None).Result;

            Assert.That(result?.LastPost, Is.EqualTo(new DateTime(2026, 12, 9, 18, 0, 0)));
        }

        [Test]
        public void ThreadPageOf20261126_ReadsAuthorsAndPostDates()
        {
            // Since Nov 26, 2026 a post has no data-author and its user link no data-user-id.
            const string url = "https://www.smogon.com/forums/threads/national-dex-ubers-teambuilding-competition.3732930/";
            var fake = new FakeHttpMessageHandler();
            fake.Map(url, Fixture("natdex-ubers-teambuilding-2026-11-26-excerpt.html"));
            Common.HttpClient = new HttpClient(fake);
            var scanner = new SmogonThreadScanner();
            var result = scanner.AnalyzeTopic(url, CancellationToken.None).Result!;
            var stored = new SmogonThreadScanner();
            stored.AnalyzeTopic(url, result.CollectedLinks, CancellationToken.None).Wait();

            // The date of the second post, not of its edit.
            Assert.That(result.LastPost, Is.EqualTo(new DateTime(2026, 11, 10, 11, 40, 0)));
            foreach (var users in new[] { scanner.NameUserTranslation, stored.NameUserTranslation })
            {
                Assert.That(users.Select(kv => $"{kv.Key} {kv.Value.NormalName} #{kv.Value.Id} {kv.Value.ProfileLink}"), Is.EquivalentTo(new[]
                {
                    "theshowdownhero TheShowdownHero #436537 /forums/members/theshowdownhero.436537/",
                    "sami Sami #604820 /forums/members/sami.604820/",
                }));
            }
        }

        #endregion

        #region Collector

        [Test]
        public void Collector_FindsSubforumsAndThreads_WithHttpsUrls()
        {
            var forum = new FakeForum();
            var section = new FakeForum.Forum { Title = "Tournaments", Path = "/forums/forums/tournaments.34/" };
            var alpha = new FakeForum.Forum { Title = "Tour Alpha", Path = "/forums/forums/tour-alpha.100/" };
            section.SubForums.Add(alpha);
            forum.Sections.Add(section);
            alpha.Threads.Add(new FakeForum.Thread { Id = 111, Slug = "alpha-round-1", Title = "Alpha Round 1", Pages = { BuildSyntheticPosts() } });
            var fake = new FakeHttpMessageHandler();
            forum.Serve(fake);

            var threads = new SmogonThreadCollector(new InMemoryDistributedCache(), new CollectorOptions { HttpClient = new HttpClient(fake) })
                .GetGeneralThreadsForForums("Tournaments").Result;

            Assert.That(threads.Keys, Is.EqualTo(new[]
            {
                "https://www.smogon.com/forums/forums/tournaments.34/",
                "https://www.smogon.com/forums/forums/tour-alpha.100/",
            }));
            Assert.That(threads["https://www.smogon.com/forums/forums/tour-alpha.100/"],
                Is.EqualTo(new[] { "https://www.smogon.com/forums/threads/alpha-round-1.111/" }));
            Assert.That(fake.Requests, Has.All.StartWith("https://"));
        }

        [TestCase("forum-index-2026-11-08.html", 1794154379)]
        [TestCase("forum-index-2026-11-14.html", 1794671071)]
        public void ForumIndexFixture_FindsTheScannedSectionsByTheirNodes(string fixture, long tournamentsLatestPost)
        {
            // The text marker ">Tournaments<" used to match a thread prefix first, which pulled VGC, BSS, TCG and Bug Reports
            // into the tournament forums; "Battle Stadium" no longer exists. Since Nov 14, 2026 the nodes and subforum links
            // no longer name their type ("node--forum", "subNodeLink--forum").
            var index = Fixture(fixture);

            var nodes = ForumPageParser.ParseNodes(index);
            Assert.That(nodes, Has.Count.EqualTo(24), "25 nodes, one of them the category Thread Cryonics");
            var tournaments = nodes.Single(node => node.Title == "Tournaments");
            Assert.That(tournaments.Url, Is.EqualTo("https://www.smogon.com/forums/forums/tournaments.34/"));
            Assert.That(tournaments.LatestPostTimestamp, Is.EqualTo(tournamentsLatestPost));
            Assert.That(nodes.Single(node => node.Title == "Smogon Metagames").Url, Is.EqualTo("https://www.smogon.com/forums/forums/smogon-metagames.725/"));
            Assert.That(nodes.Single(node => node.Title == "Ruins of Alph").LatestPostTimestamp, Is.GreaterThan(0));
            Assert.That(nodes.Select(node => node.Title), Does.Contain("Pokémon Showdown!"), "HTML entities are decoded");

            var links = ForumPageParser.ParseSubNodeLinks(index);
            Assert.That(links.Single(link => link.Title == "PS! Tournaments").Url, Is.EqualTo(SmogonThreadCollector.PsTournamentsUrl));
            Assert.That(links.Single(link => link.Title == "Battle Stadium Singles").Url,
                Is.EqualTo("https://www.smogon.com/forums/forums/battle-stadium-singles.532/"));
            Assert.That(links.Select(link => link.Url), Has.None.Contains("/link-forums/"), "link forums are skipped");
            Assert.That(links, Has.Count.EqualTo(506), "every subforum link, without the 78 link forums and 5 categories");
        }

        [TestCase("tournaments-listing-2026-11-08-page-1.html", 1794167746, 52, 13)]
        [TestCase("tournaments-listing-2026-11-14-page-1.html", 1794670472, 51, 12)]
        public void ForumListingFixture_ParsesThreadsAndSubforums(string fixture, long circuitsLatestPost, int threadCount, int stickies)
        {
            var listing = Fixture(fixture);

            var subForums = ForumPageParser.ParseNodes(listing);
            Assert.That(subForums, Has.Count.EqualTo(12));
            var circuits = subForums.Single(node => node.Title == "Circuit Tournaments");
            Assert.That(circuits.Url, Is.EqualTo("https://www.smogon.com/forums/forums/circuit-tournaments.351/"));
            Assert.That(circuits.LatestPostTimestamp, Is.EqualTo(circuitsLatestPost));

            var threads = ForumPageParser.ParseThreads(listing);
            Assert.That(threads, Has.Count.EqualTo(threadCount), "all items but one, a moved-thread redirect");
            Assert.That(threads.TakeWhile(thread => thread.Sticky).Count(), Is.EqualTo(stickies));
            Assert.That(threads.Skip(stickies).Where(thread => thread.Sticky), Is.Empty);
            Assert.That(threads.Select(thread => thread.Title), Has.None.Contains("&#039;").And.None.Contains("&amp;"));
            Assert.That(threads.Where(thread => !thread.Sticky).Select(thread => thread.LatestPostTimestamp),
                Is.Ordered.Descending, "listings are sorted by latest post");
            Assert.That(threads.Max(thread => thread.LastPage), Is.GreaterThan(1), "page jumps give the last page");
        }

        [Test]
        public void ForumListingFixture_ParsesAThreadItem()
        {
            var threads = ForumPageParser.ParseThreads(Fixture("tournaments-listing-2026-11-08-page-1.html"));

            var first = threads[0];
            Assert.That(first.ThreadId, Is.EqualTo(3788984));
            Assert.That(first.Url, Is.EqualTo("https://www.smogon.com/forums/threads/programming-note-for-hosts-images-in-tournament-ops.3788984/"));
            Assert.That(first.Title, Is.EqualTo("Programming Note for Hosts: Images in Tournament OPs"));
            Assert.That(first.Locked, Is.True);
            Assert.That(first.LatestPostTimestamp, Is.EqualTo(1790547298));
        }

        [Test]
        public void ForumListingOf20261126_ReadsTheDatesInDynamicTime()
        {
            // Since Nov 26, 2026 the <time> tags carry no data-timestamp; a <dynamic-time timestamp> inside them does.
            var listing = Fixture("tournaments-listing-2026-11-26-excerpt.html");

            Assert.That(ForumPageParser.ParseNodes(listing).Single().LatestPostTimestamp, Is.EqualTo(1795669950));
            var threads = ForumPageParser.ParseThreads(listing);
            Assert.That(threads.Select(thread => (thread.ThreadId, thread.LatestPostTimestamp, thread.Sticky, thread.Locked, thread.LastPage)), Is.EqualTo(new[]
            {
                (3707805L, 1663091574L, true, true, 1),
                (3781440L, 1777217381L, false, true, 8),
                (3736764L, 1772980014L, false, false, 1),
            }));
        }

        [Test]
        public void ExtractImportantLines_KeepsTheSameLinesAsAFullScan()
        {
            // The crawl state stores these lines per page; parsing them must give what parsing the whole thread gives.
            var scanner = ScanFixtureThread(out _, out var result);
            for (var page = 1; page <= 5; page++)
            {
                Assert.That(
                    SmogonThreadScanner.ExtractImportantLines(FixtureThreadUrl, page, Fixture($"ost-xvii-finals-page-{page}.html")),
                    Is.EqualTo(result.CollectedLinks[page - 1]), $"page {page}");
            }

            const string uuUrl = "https://www.smogon.com/forums/threads/the-uu-open-xii-round-2-replays-mandatory-no-exceptions.3721437/";
            var fake = new FakeHttpMessageHandler();
            for (var page = 1; page <= 5; page++)
            {
                fake.Map(page == 1 ? uuUrl : uuUrl + "page-" + page, Fixture($"uu-open-xii-r2-page-{page}.html"));
            }
            Common.HttpClient = new HttpClient(fake);
            var uuResult = new SmogonThreadScanner().AnalyzeTopic(uuUrl, CancellationToken.None).Result!;
            for (var page = 1; page <= 5; page++)
            {
                Assert.That(
                    SmogonThreadScanner.ExtractImportantLines(uuUrl, page, SmogonPages.BreakLines(Fixture($"uu-open-xii-r2-page-{page}.html"))),
                    Is.EqualTo(uuResult.CollectedLinks[page - 1]), $"UU Open page {page}");
            }
        }

        #endregion

        #region HTTP configuration

        [Test]
        public void Common_OfficialTournamentSite_UsesHttps()
        {
            Assert.That(Common.OfficialTournamentSite, Does.StartWith("https://"));
        }

        [Test]
        public void PlainHttpHandler_EnablesAutomaticDecompression()
        {
            using var handler = PoliteHttpMessageHandler.CreatePlainHttpHandler();
            Assert.That(handler.AutomaticDecompression, Is.EqualTo(System.Net.DecompressionMethods.All));
        }

        [Test]
        public void PlainHttpHandler_FollowsOnlyAFewRedirects()
        {
            // Every redirect of Smogon's search since Dec 13, 2026 starts another search there.
            using var handler = PoliteHttpMessageHandler.CreatePlainHttpHandler();
            Assert.That(handler.MaxAutomaticRedirections, Is.EqualTo(3));
        }

        [TestCase("\t<article class=\"message message--post js-post js-inlineModContainer  \"", true, true, TestName = "Post until 2026-11-13")]
        [TestCase("\t<article class=\"message js-post js-inlineModContainer  \"", true, true, TestName = "Post since 2026-11-14")]
        [TestCase("\t<article class=\"message js-post  \"", true, true, TestName = "Post since 2026-11-24")]
        [TestCase("\t<article class=\"message message--article js-post js-inlineModContainer  \"", true, false, TestName = "First post of an article thread")]
        [TestCase("\t\t<article class=\"message-body js-selectToQuote\">", false, false, TestName = "Post body")]
        public void SmogonPages_PostStart(string line, bool isPost, bool countedByTheScanner)
        {
            Assert.That(SmogonPages.ContainsPost(line), Is.EqualTo(isPost));
            Assert.That(SmogonPages.IsPostStart(line), Is.EqualTo(countedByTheScanner));
        }

        [Test]
        public void SmogonPages_ArticleThreadWithOnlyItsFirstPost_IsAThreadPage()
        {
            const string url = "https://www.smogon.com/forums/threads/x.1/";
            Assert.DoesNotThrow(() => SmogonPages.EnsureThreadPage(
                "<html data-template=\"thread_view\">\n\t<article class=\"message message--article js-post js-inlineModContainer  \"\n</html>", url));
            Assert.Throws<UnexpectedPageException>(() => SmogonPages.EnsureThreadPage("<html data-template=\"thread_view\">\n</html>", url));
        }

        // Lines of real posts. Smogon shows its dates in US Eastern time.
        [TestCase("title=\"Nov 5, 2026 at 1:48 PM\" itemprop=\"datePublished\"><dynamic-time timestamp=\"1793904534\" date=\"Nov 5, 2026\" time=\"1:48 PM\">Nov 5, 2026</dynamic-time>",
            "2026-11-05 13:48", TestName = "Post date until 2026-12-12")]
        [TestCase("title=\"1:48 PM (37 days, 17 hours, 57 minutes ago)\" itemprop=\"datePublished\"><dynamic-time timestamp=\"1793904534\">Nov 5, 2026</dynamic-time>",
            "2026-11-05 13:48", TestName = "Post date since 2026-12-13")]
        [TestCase("title=\"Dec 7, 2026 (6 days, 4 hours, 11 minutes ago)\"><dynamic-time timestamp=\"1796632446\">Monday at 3:34 AM</dynamic-time>",
            "2026-12-07 03:34", TestName = "Post date since 2026-12-13, last week")]
        [TestCase("title=\"12:15 AM (5 years, 266 days, 8 hours, 33 minutes ago)\"><dynamic-time timestamp=\"1616386503\">Mar 22, 2021</dynamic-time>",
            "2021-03-22 00:15", TestName = "Post date since 2026-12-13, in summer time")]
        [TestCase("datetime=\"2026-12-09T00:35:14Z\"><dynamic-time timestamp=\"1796776514\"></dynamic-time>",
            "2026-12-08 19:35", TestName = "Post date since 2026-12-18")]
        // Any one form is enough.
        [TestCase("datetime=\"2026-12-09T00:35:14Z\">", "2026-12-08 19:35", TestName = "Post date only in datetime")]
        [TestCase("datetime=\"2026-12-08T19:35:14-0500\">", "2026-12-08 19:35", TestName = "Post date only in datetime, with offset")]
        [TestCase("data-timestamp=\"1796776514\">", "2026-12-08 19:35", TestName = "Post date only in data-timestamp")]
        [TestCase("title=\"Dec 8, 2026 at 7:35 PM\">", "2026-12-08 19:35", TestName = "Post date only in the title")]
        public void SmogonPages_GetPostDate(string timeTag, string date)
        {
            var line = "\t\t\t\t\t<time  class=\"u-dt\" dir=\"auto\" " + timeTag + "</time>";
            Assert.That(SmogonPages.IsPostDateLine(line), Is.True);
            Assert.That(SmogonPages.GetPostDate(line)?.ToString("yyyy-MM-dd HH:mm"), Is.EqualTo(date));
        }

        // The second post loses one marker; today's case is the unknown start.
        [TestCase("", "", null, TestName = "Posts in the markup since 2026-12-14")]
        [TestCase("<article class=\"message js-post", "<article class=\"message message--new js-post", "known start", TestName = "Post in an unknown markup")]
        [TestCase("<h4 class=\"message-name\">", "<h4 class=\"message-user\">", "author", TestName = "Post without its name line")]
        [TestCase("id=\"js-post-", "id=\"post-", "js-post-N", TestName = "Post without its id")]
        [TestCase("message-attribution--split", "message-attribution--new", "attribution header", TestName = "Post without the attribution header")]
        [TestCase("<time ", "<span ", "date", TestName = "Post without a date")]
        [TestCase("<dynamic-time timestamp=", "<dynamic-time ts=", null, TestName = "Post with its date only in datetime")]
        [TestCase("(?:datetime|timestamp)=", "x=", "date", TestName = "Post with a date the scanner can't read")]
        [TestCase("<quotable-text class=\"message-body\">", "<div class=\"message-body\">", "body", TestName = "Post without a known body")]
        [TestCase("</article>", "</div>", "single end", TestName = "Post without its end")]
        [TestCase("</quotable-text>", "</article></quotable-text>", "single end", TestName = "Post with two ends")]
        public void SmogonPages_EnsureThreadPage_NeedsEveryPostMarker(string marker, string replacement, string missing)
        {
            const string url = "https://www.smogon.com/forums/threads/x.1/";
            var post = new SyntheticPages.Post { Author = "Ann", UserId = 1, BodyLines = ["Ann vs Bob"] };
            var page = SyntheticPages.ThreadPage("Tour", [post, post]);
            var second = page.LastIndexOf("<article class=\"message js-post");
            page = SmogonPages.BreakLines(marker == "" ? page : page[..second] + Regex.Replace(page[second..], marker, replacement));

            if (missing == null)
            {
                Assert.DoesNotThrow(() => SmogonPages.EnsureThreadPage(page, url));
                return;
            }
            var error = Assert.Throws<UnexpectedPageException>(() => SmogonPages.EnsureThreadPage(page, url))!;
            Assert.That(error.Message, Does.Contain("post 2 has no").And.Contain(missing));
        }

        [Test]
        public void SmogonPages_RealThreadPages_HaveEveryPostMarker()
        {
            var pages = Directory.GetFiles(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures"), "*.html")
                .Select(path => (Name: Path.GetFileName(path), Html: File.ReadAllText(path)))
                .Where(page => SmogonPages.HasTemplate(page.Html, "thread_view") || SmogonPages.HasTemplate(page.Html, "thread_view_type_poll")).ToList();
            Assert.That(pages, Has.Count.EqualTo(20));
            Assert.That(pages.Select(page => page.Name + ": " + SmogonPages.UnreadablePost(SmogonPages.BreakLines(page.Html))), Has.All.EndsWith(": "));
        }

        [Test]
        public void SmogonPages_ThreadPageOf20261126_NeedsTheNameLine()
        {
            // Since 2026-11-26 the name line is the only place of a post's author.
            var page = Fixture("natdex-ubers-teambuilding-2026-11-26-excerpt.html");
            var second = page.LastIndexOf("<article class=\"message js-post");
            page = page[..second] + Regex.Replace(page[second..], "\n[^\n]*<h4 class=\"message-name\">[^\n]*", "");

            var error = Assert.Throws<UnexpectedPageException>(() => SmogonPages.EnsureThreadPage(page, "https://www.smogon.com/forums/threads/x.1/"))!;
            Assert.That(error.Message, Does.Contain("post 2 has no author"));
        }

        [Test]
        public void SmogonPages_BotCheckIsRecognized()
        {
            Assert.That(SmogonPages.IsBotCheck("<p id=\"m\">Checking your browser...</p><script>document.cookie = \"xf_smogon_gate=\" + n</script>"), Is.True);
            Assert.That(SmogonPages.IsBotCheck(Fixture("ost-xvii-finals-page-1.html")), Is.False);
            Assert.That(SmogonPages.IsBotCheck(Fixture("ost-xvii-finals-page-1.html").Replace("</article>", "my browser is stuck at Checking your browser, cookie xf_smogon_gate</article>")),
                Is.False, "a post about the gate is no bot check");
            Assert.That(SmogonPages.IsBotCheck("<html><body><p id=\"m\">Checking your browser...</p><script>document.cookie = \"forum_gate=\" + n</script>"), Is.True, "since 2026-11-24");
            Assert.That(SmogonPages.IsBotCheck("<html class=\"template-thread_view\">\n<p>Checking your browser, cookie forum_gate=</p>"), Is.False, "a post about the gate, since 2026-11-24");
        }

        [TestCase("<html data-template=\"forum_view\">", true, TestName = "Template until 2026-11-23")]
        [TestCase("<html id=\"forum\" lang=\"en-US\"\n\tdata-app=\"public\"\n\tclass=\"template-forum_view\">", true, TestName = "Template since 2026-11-24")]
        [TestCase("<html class=\"has-no-js template-forum_view\">", true, TestName = "Template among other classes")]
        [TestCase("<html class=\"template-forum_view_x\">", false, TestName = "Longer template name")]
        [TestCase("<html class=\"template-forum_list\">", false, TestName = "Other template")]
        [TestCase("<html>\n<body class=\"template-forum_view\">", false, TestName = "Class not on the html tag")]
        [TestCase("<html lang=\"en-US\">", false, TestName = "No template")]
        public void SmogonPages_EnsureTemplate(string page, bool isForumView)
        {
            const string url = "https://www.smogon.com/forums/forums/tournaments.34/";
            if (isForumView)
            {
                Assert.DoesNotThrow(() => SmogonPages.EnsureTemplate(page, url, "forum_view"));
            }
            else
            {
                Assert.Throws<UnexpectedPageException>(() => SmogonPages.EnsureTemplate(page, url, "forum_view"));
            }
        }

        [Test]
        public void SmogonPages_ThreadIdsAndPageUrls()
        {
            Assert.That(SmogonPages.TryGetThreadId("https://www.smogon.com/forums/threads/spl-xiii-replays.3695657/", out var id), Is.True);
            Assert.That(id, Is.EqualTo(3695657));
            Assert.That(SmogonPages.TryGetThreadId("https://www.smogon.com/forums/threads/3695657/", out id), Is.True);
            Assert.That(id, Is.EqualTo(3695657));
            Assert.That(SmogonPages.TryGetThreadId("https://www.smogon.com/forums/forums/tournaments.34/", out _), Is.False);
            Assert.That(SmogonPages.PageUrl("https://www.smogon.com/forums/threads/a.1/", 1), Is.EqualTo("https://www.smogon.com/forums/threads/a.1/"));
            Assert.That(SmogonPages.PageUrl("https://www.smogon.com/forums/threads/a.1/", 3), Is.EqualTo("https://www.smogon.com/forums/threads/a.1/page-3"));
        }

        [Test]
        public void Common_EnumerateLines_MatchesStringSplitExactly()
        {
            foreach (var text in new[] { "", "a", "a\nb", "a\n", "\n", "a\n\nb", "line1\nline2\n" })
            {
                Assert.That(Common.EnumerateLines(text), Is.EqualTo(text.Split('\n')), $"input: '{text}'");
            }
        }

        [Test]
        public void Common_SanitizeFileName_ReplacesInvalidCharacters()
        {
            Assert.That(Common.SanitizeFileName("alice"), Is.EqualTo("alice"));
            Assert.That(Common.SanitizeFileName("sacri'"), Is.EqualTo("sacri'"));
            Assert.That(Common.SanitizeFileName("a<b>c:d\"e/f\\g|h?i*j"), Is.EqualTo("a_b_c_d_e_f_g_h_i_j"));
            Assert.That(Common.SanitizeFileName("tab\tandcontrol"), Is.EqualTo("tab_andcontrol"));
            Assert.That(Common.SanitizeFileName(""), Is.EqualTo("_"));
        }

        [Test]
        public void Common_SanitizeFileName_CapsOverlongNamesDeterministically()
        {
            // Garbage or pathological names must never produce a file name exceeding OS limits.
            var longNameA = new string('a', 300);
            var longNameB = new string('a', 299) + "b";

            var sanitizedA = Common.SanitizeFileName(longNameA);
            Assert.That(sanitizedA.Length, Is.LessThanOrEqualTo(100));
            Assert.That(sanitizedA, Does.StartWith("aaaa"));
            Assert.That(Common.SanitizeFileName(longNameA), Is.EqualTo(sanitizedA), "must be deterministic");
            Assert.That(Common.SanitizeFileName(longNameB), Is.Not.EqualTo(sanitizedA),
                "different names must not collide after truncation");
        }

        #endregion

        #region Finalizer

        [Test]
        public void Finalize_RemovesIrrelevantMatches_AndInfersWinnersFromLaterRounds()
        {
            var thread1 = new Data.Thread { Name = "Tour Round 1" };
            var thread1Again = new Data.Thread { Name = "Tour Round 1" };
            var thread2 = new Data.Thread { Name = "Other Cup 3" };

            var m1 = new TournamentMatch { FirstUser = "alice", SecondUser = "bob", Thread = thread1, PostDate = new DateTime(2021, 1, 1) };
            var m2 = new TournamentMatch { FirstUser = "alice", SecondUser = "carol", Thread = thread1Again, PostDate = new DateTime(2021, 2, 1) };
            var m3 = new TournamentMatch { FirstUser = "alice", SecondUser = "dave", Thread = thread2, PostDate = new DateTime(2021, 3, 1) };
            var m4 = new TournamentMatch { FirstUser = "alice", SecondUser = "eve", Thread = thread1, Irrelevant = true };

            var alice = new User { Name = "alice" };
            alice.Matches.Add(m1);
            alice.Matches.Add(m2);
            alice.Matches.Add(m3);
            alice.Matches.Add(m4);

            new SmogonFinalizer().Finalize(new Dictionary<string, User> { { "alice", alice } });

            Assert.That(alice.Matches.Count, Is.EqualTo(3));
            Assert.That(alice.Matches, Does.Not.Contain(m4));

            // m1 has a later match (m2) in the same normalized thread => alice advanced => won m1.
            Assert.That(m1.Winner, Is.EqualTo("alice"));
            Assert.That(m1.WinnerGuessed, Is.True);
            Assert.That(m1.Finished, Is.True);
            // m2 is the latest in its thread, m3 is alone in its thread: no inference.
            Assert.That(m2.Winner, Is.Null);
            Assert.That(m3.Winner, Is.Null);
            Assert.That(m2.WinnerGuessed || m3.WinnerGuessed, Is.False);
        }

        [Test]
        public void Finalize_DoesNotOverrideExistingWinners()
        {
            var thread = new Data.Thread { Name = "Tour Round 1" };
            var m1 = new TournamentMatch { FirstUser = "alice", SecondUser = "bob", Thread = thread, PostDate = new DateTime(2021, 1, 1), Winner = "bob" };
            var m2 = new TournamentMatch { FirstUser = "alice", SecondUser = "carol", Thread = thread, PostDate = new DateTime(2021, 2, 1) };

            var alice = new User { Name = "alice" };
            alice.Matches.Add(m1);
            alice.Matches.Add(m2);

            new SmogonFinalizer().Finalize(new Dictionary<string, User> { { "alice", alice } });

            Assert.That(m1.Winner, Is.EqualTo("bob"));
            Assert.That(m1.WinnerGuessed, Is.False);
        }

        #endregion

        #region Data types

        [Test]
        public void TournamentMatch_WritesWinnerGuessedOnlyWhenTrue()
        {
            var named = JsonConvert.SerializeObject(new TournamentMatch { Winner = "alice" });
            var guessed = JsonConvert.SerializeObject(new TournamentMatch { Winner = "alice", WinnerGuessed = true });

            Assert.That(named, Does.Not.Contain("\"g\""));
            Assert.That(guessed, Does.Contain("\"g\":true"));
            Assert.That(JsonConvert.DeserializeObject<TournamentMatch>(named)!.WinnerGuessed, Is.False);
            Assert.That(JsonConvert.DeserializeObject<TournamentMatch>(guessed)!.WinnerGuessed, Is.True);
        }

        [Test]
        public void User_ToString_PinsFormat()
        {
            var user = new User { Name = "alice", Id = 5 };
            user.Matches.Add(new TournamentMatch
            {
                FirstUser = "alice",
                SecondUser = "bob",
                Thread = new Data.Thread { Name = "T" },
            });

            Assert.That(user.ToString(), Is.EqualTo(
                "The user 'alice' with the id 5 has the following matches:\r\n" +
                "alice vs. bob in T\r\n"));
        }

        #endregion
    }
}
