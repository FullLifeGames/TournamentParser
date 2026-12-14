using Microsoft.Data.Sqlite;
using NeoSmart.Caching.Sqlite;
using Newtonsoft.Json;
using System.Globalization;
using TournamentParser.Parser;
using TournamentParser.ThreadCollector;
using TournamentParser.Util;

const string CachePath = "SmogonTournamentParser.db";
const string Usage = """
    Usage: TournamentParser.Cmd [--full] [--no-search] [--delay <seconds>] [--recent-days <days>]
                                [--max-requests <count>] [--headed]
           TournamentParser.Cmd --repair-forum-threads <covered-until> [--dry-run]

      --full                  Ignore the stored state and read every listing and thread page again.
      --no-search             Do not ask Smogon's search which new posts hold replays; read the new
                              pages of every changed tournament thread instead.
      --delay <seconds>       Pause between two requests to Smogon (default 2).
      --recent-days <days>    Open tournament threads with posts younger than this are checked in every
                              run for locks and title changes (default 7, 0 turns it off).
      --max-requests <count>  Stop after this many requests; the next run continues from there
                              (default 0, no limit).
      --headed                Show the browser window that passes the bot check.
      --repair-forum-threads <covered-until>
                              Instead of a run: give every forum back the stored threads that its listing
                              showed last (the run of 2026-11-26 dropped them all), list every forum in the
                              next run and search from <covered-until> (UTC) on. Sends no request.
      --dry-run               With --repair-forum-threads: print the changes, write nothing.

    The crawl state is kept in SmogonTournamentParser.db. After the first run, only new activity is read:
    page 1 of changed threads, and of tournament threads the new pages with replay posts.
    Smogon's bot check is passed with Chromium (Playwright), which is downloaded on the first run;
    after that, pages are loaded as plain HTTP with the cookie the browser got.
    Exit codes: 0 done, 1 error, 2 bot check or unexpected page, 3 request limit reached, 64 usage.
    Output files are written only after a complete run.
    """;

var collectorOptions = new CollectorOptions();
var httpOptions = new PoliteHttpOptions();
var browserOptions = new PlaywrightHttpOptions();
DateTime? repairCoveredUntil = null;
var dryRun = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--full":
            collectorOptions.FullRefresh = true;
            break;
        case "--no-search":
            collectorOptions.UseSearch = false;
            break;
        case "--headed":
            browserOptions.Headless = false;
            break;
        case "--delay" when i + 1 < args.Length && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0:
            httpOptions.MinDelay = TimeSpan.FromSeconds(seconds);
            i++;
            break;
        case "--recent-days" when i + 1 < args.Length && int.TryParse(args[i + 1], out var days) && days >= 0:
            collectorOptions.RecentActivityWindow = TimeSpan.FromDays(days);
            i++;
            break;
        case "--max-requests" when i + 1 < args.Length && int.TryParse(args[i + 1], out var maxRequests) && maxRequests >= 0:
            collectorOptions.MaxRequests = maxRequests;
            i++;
            break;
        case "--repair-forum-threads" when i + 1 < args.Length
            && DateTime.TryParse(args[i + 1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var coveredUntil):
            repairCoveredUntil = coveredUntil;
            i++;
            break;
        case "--dry-run":
            dryRun = true;
            break;
        default:
            Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
            Console.Error.WriteLine(Usage);
            return 64;
    }
}
if (dryRun && repairCoveredUntil == null)
{
    Console.Error.WriteLine("--dry-run only goes with --repair-forum-threads.");
    Console.Error.WriteLine(Usage);
    return 64;
}

SQLitePCL.Batteries_V2.Init();

if (repairCoveredUntil is DateTime repairUntil)
{
    if (!File.Exists(CachePath))
    {
        Console.Error.WriteLine($"{CachePath} not found in {Environment.CurrentDirectory}.");
        return 1;
    }
    var storedCache = new SqliteCache(new SqliteCacheOptions { MemoryOnly = false, CachePath = CachePath });
    foreach (var line in CrawlStateRepair.RebuildForumThreads(storedCache, StoredKeys(), repairUntil, dryRun))
    {
        Console.WriteLine(line);
    }
    return 0;
}

// Plain HTTP; the browser starts for the first bot check and passes its cookie on.
var httpHandler = new PoliteHttpMessageHandler(httpOptions, new BrowserCookieHttpMessageHandler(new PlaywrightHttpMessageHandler(browserOptions)));
Common.HttpClient = PoliteHttpMessageHandler.CreateClient(httpHandler);

try
{
    var cache = new SqliteCache(new SqliteCacheOptions { MemoryOnly = false, CachePath = CachePath });
    collectorOptions.UnlistedThreads = CrawlStateRepair.FindUnlistedThreads(cache, StoredKeys());
    var tournament = new SmogonParser(cache, collectorOptions);
    var nameUserTranslation = await tournament.GetMatchesForUsers().ConfigureAwait(false);

    // write text directly to a file
    using (var file = File.CreateText("output.txt"))
    {
        foreach (var user in nameUserTranslation.Values.Where((user) => !user.Matches.IsEmpty))
        {
            file.WriteLine(user.ToString());
        }
    }

    // serialize JSON directly to a file
    using (var file = File.CreateText("output.json"))
    {
        var serializer = new JsonSerializer();
        serializer.Serialize(file, nameUserTranslation);
    }

    // serialize each user's data into its own JSON file
    var usersDirectory = Directory.CreateDirectory("users");
    foreach (var user in nameUserTranslation)
    {
        var fileName = Common.SanitizeFileName(user.Key) + ".json";
        using (var file = File.CreateText(Path.Combine(usersDirectory.FullName, fileName)))
        {
            var serializer = new JsonSerializer();
            serializer.Serialize(file, user.Value);
        }
    }

    // which forum every known thread sits in; written to a temporary file and moved, so that a reader never sees half of it
    using (var file = File.CreateText("forums.json.tmp"))
    {
        var serializer = new JsonSerializer();
        serializer.Serialize(file, tournament.GetForumTree());
    }
    File.Move("forums.json.tmp", "forums.json", overwrite: true);
    return 0;
}
catch (Exception e) when (e is SmogonAccessBlockedException or UnexpectedPageException)
{
    // Threads read before the stop are stored; the next run continues from there.
    Console.Error.WriteLine(e.Message);
    return 2;
}
catch (RequestBudgetExhaustedException e)
{
    Console.Error.WriteLine(e.Message);
    return 3;
}
catch (Exception e)
{
    Console.Error.WriteLine(e);
    return 1;
}
finally
{
    Console.WriteLine(httpHandler.Statistics);
    // Closes the browser
    Common.HttpClient.Dispose();
}

// IDistributedCache cannot list its entries; the table of NeoSmart.Caching.Sqlite can.
static List<string> StoredKeys()
{
    var keys = new List<string>();
    using var connection = new SqliteConnection("Data Source=" + CachePath);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT key FROM cache WHERE key LIKE $prefix";
    command.Parameters.AddWithValue("$prefix", CrawlStateRepair.KeyPrefix + "%");
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        keys.Add(reader.GetString(0));
    }
    return keys;
}
