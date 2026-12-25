using CleanSuite.History;
using CleanSuite.Safety;
using Microsoft.Data.Sqlite;

namespace CleanSuite.Tests;

/// <summary>
/// Erase history, Firefox: cleaning places.sqlite and favicons.sqlite of an old and of a current browser, through the planner and
/// the executor. Synthetic databases in temp sandboxes only.
/// </summary>
public class FirefoxHistoryTests
{
    private sealed class Processes(Func<string, bool> running) : IProcessProbe
    {
        public bool IsRunning(string exeName) => running(exeName);
    }

    private static readonly IProcessProbe NoneRunning = new Processes(_ => false);

    private static void Sql(string db, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(string db, string sql)
    {
        using var c = Sqlite.Open(db, readOnly: true);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static HistoryExecutor Executor(Sandbox sb, IProcessProbe? processes = null) => new(new ProtectedPaths(), Path.Combine(sb.Root, "_j"),
        backupFolder: Path.Combine(sb.Root, "_bak"), processes: processes ?? NoneRunning);

    /// <summary>A profile folder with prefs.js, listed in profiles.ini.</summary>
    private static string Profile(Sandbox sb)
    {
        var ff = Path.Combine(sb.Root, @"Roaming\Mozilla\Firefox");
        var profile = Path.Combine(ff, @"Profiles\p1");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "");
        File.WriteAllText(Path.Combine(ff, "profiles.ini"), "[Profile0]\r\nName=p1\r\nIsRelative=1\r\nPath=Profiles/p1\r\n");
        return profile;
    }

    private static HistoryPlan Plan(Sandbox sb, FirefoxItems items, IProcessProbe? processes = null)
    {
        var (roaming, local) = (Path.Combine(sb.Root, "Roaming"), Path.Combine(sb.Root, "Local"));
        var files = new RulePlanner(new TokenExpander(new Dictionary<string, string> { ["APPDATA"] = roaming, ["LOCALAPPDATA"] = local }, s => s));
        return new FirefoxCleaner(files, processes ?? NoneRunning).Plan(items, new CookieWhitelist(Array.Empty<string>()),
            new UserFolders { Users = [(roaming, local)] });
    }

    [Fact]
    public void Cleaning_an_old_database_keeps_place_queries_and_drops_unvisited_pages()
    {
        using var sb = new Sandbox();
        var db = Path.Combine(sb.Root, "places.sqlite");
        Sql(db, """
            CREATE TABLE moz_places (id INTEGER PRIMARY KEY, url TEXT, frecency INTEGER DEFAULT -1, visit_count INTEGER DEFAULT 0);
            CREATE TABLE moz_historyvisits (id INTEGER PRIMARY KEY, place_id INTEGER);
            CREATE TABLE moz_bookmarks (id INTEGER PRIMARY KEY, fk INTEGER, parent INTEGER);
            CREATE TABLE moz_anno_attributes (id INTEGER PRIMARY KEY, name TEXT);
            CREATE TABLE moz_annos (id INTEGER PRIMARY KEY, place_id INTEGER, anno_attribute_id INTEGER, mime_type TEXT, content TEXT,
                flags INTEGER, expiration INTEGER, type INTEGER, dateAdded INTEGER, lastModified INTEGER);
            CREATE TABLE moz_items_annos (id INTEGER PRIMARY KEY, item_id INTEGER, anno_attribute_id INTEGER, mime_type TEXT, content TEXT,
                flags INTEGER, expiration INTEGER, type INTEGER, dateAdded INTEGER, lastModified INTEGER);
            CREATE TABLE moz_inputhistory (place_id INTEGER, input TEXT, use_count INTEGER);
            CREATE TABLE moz_hosts (id INTEGER PRIMARY KEY, host TEXT);
            INSERT INTO moz_places (id, url) VALUES (1, 'place:sort=8&maxResults=10'), (2, 'https://example.org/'), (3, 'https://kept.example/');
            INSERT INTO moz_historyvisits (place_id) VALUES (2);
            INSERT INTO moz_bookmarks (fk, parent) VALUES (3, 1);
            INSERT INTO moz_hosts (host) VALUES ('example.org');
            """);
        Assert.True(FirefoxCleaner.PlacesHasHistory(db));
        var res = Executor(sb).Execute([new SqlBatchAction { ItemKey = "firefox.history", Target = db, Statements = FirefoxCleaner.PlacesStatements, Description = "t" }]);
        Assert.Empty(res.Failed);                                                     // tables and columns this browser does not have are skipped
        Assert.Equal("1,3", Scalar(db, "SELECT group_concat(id) FROM (SELECT id FROM moz_places ORDER BY id)"));   // the query and the bookmark stay
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM moz_historyvisits"));
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM moz_hosts"));
        Assert.False(FirefoxCleaner.PlacesHasHistory(db));
    }

    /// <summary>The tables of a current Firefox that hold history, with its foreign keys.</summary>
    private const string CurrentPlaces = """
        CREATE TABLE moz_origins (id INTEGER PRIMARY KEY, prefix TEXT NOT NULL, host TEXT NOT NULL, frecency INTEGER NOT NULL, UNIQUE (prefix, host));
        CREATE TABLE moz_places (id INTEGER PRIMARY KEY, url LONGVARCHAR, title LONGVARCHAR, rev_host LONGVARCHAR, visit_count INTEGER DEFAULT 0,
            hidden INTEGER DEFAULT 0 NOT NULL, typed INTEGER DEFAULT 0 NOT NULL, frecency INTEGER DEFAULT -1 NOT NULL, last_visit_date INTEGER,
            guid TEXT, foreign_count INTEGER DEFAULT 0 NOT NULL, url_hash INTEGER DEFAULT 0 NOT NULL, description TEXT, preview_image_url TEXT,
            site_name TEXT, origin_id INTEGER REFERENCES moz_origins(id), recalc_frecency INTEGER NOT NULL DEFAULT 0, alt_frecency INTEGER,
            recalc_alt_frecency INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE moz_historyvisits (id INTEGER PRIMARY KEY, from_visit INTEGER, place_id INTEGER, visit_date INTEGER, visit_type INTEGER, session INTEGER);
        CREATE TABLE moz_inputhistory (place_id INTEGER NOT NULL, input LONGVARCHAR NOT NULL, use_count INTEGER, PRIMARY KEY (place_id, input));
        CREATE TABLE moz_bookmarks (id INTEGER PRIMARY KEY, type INTEGER, fk INTEGER DEFAULT NULL, parent INTEGER, position INTEGER, title LONGVARCHAR);
        CREATE TABLE moz_anno_attributes (id INTEGER PRIMARY KEY, name VARCHAR(32) UNIQUE NOT NULL);
        CREATE TABLE moz_annos (id INTEGER PRIMARY KEY, place_id INTEGER NOT NULL, anno_attribute_id INTEGER, content LONGVARCHAR, flags INTEGER DEFAULT 0,
            expiration INTEGER DEFAULT 0, type INTEGER DEFAULT 0, dateAdded INTEGER DEFAULT 0, lastModified INTEGER DEFAULT 0);
        CREATE TABLE moz_items_annos (id INTEGER PRIMARY KEY, item_id INTEGER NOT NULL, anno_attribute_id INTEGER, content LONGVARCHAR,
            flags INTEGER DEFAULT 0, expiration INTEGER DEFAULT 0, type INTEGER DEFAULT 0, dateAdded INTEGER DEFAULT 0, lastModified INTEGER DEFAULT 0);
        CREATE TABLE moz_places_metadata_search_queries (id INTEGER PRIMARY KEY, terms TEXT NOT NULL UNIQUE);
        CREATE TABLE moz_places_metadata (id INTEGER PRIMARY KEY, place_id INTEGER NOT NULL, referrer_place_id INTEGER, total_view_time INTEGER NOT NULL DEFAULT 0,
            search_query_id INTEGER, FOREIGN KEY (place_id) REFERENCES moz_places(id) ON DELETE CASCADE,
            FOREIGN KEY (search_query_id) REFERENCES moz_places_metadata_search_queries(id) ON DELETE CASCADE);
        INSERT INTO moz_origins VALUES (1, 'https://', 'secret.example', 100), (2, 'https://', 'kept.example', 50);
        INSERT INTO moz_places (id, url, title, rev_host, visit_count, typed, last_visit_date, origin_id) VALUES
            (1, 'https://secret.example/page', 'secret.example page', 'elpmaxe.terces.', 7, 1, 1700000000000000, 1),
            (2, 'https://kept.example/', 'kept', 'elpmaxe.tpek.', 9, 1, 1700000000000001, 2),
            (3, 'place:parent=toolbar', NULL, NULL, 0, 0, NULL, NULL);
        INSERT INTO moz_historyvisits (place_id, visit_date) VALUES (1, 1), (2, 2);
        INSERT INTO moz_inputhistory VALUES (1, 'secret.example', 1);
        INSERT INTO moz_bookmarks (type, fk, parent, title) VALUES (1, 2, 1, 'kept');
        INSERT INTO moz_places_metadata_search_queries VALUES (1, 'secret.example search');
        INSERT INTO moz_places_metadata (place_id, total_view_time, search_query_id) VALUES (1, 5000, 1), (2, 6000, NULL);
        """;

    [Fact]
    public void Cleaning_a_current_profile_leaves_no_trace_of_a_visited_site_and_keeps_bookmarks()
    {
        using var sb = new Sandbox();
        var profile = Profile(sb);
        var places = Path.Combine(profile, "places.sqlite");
        var icons = Path.Combine(profile, "favicons.sqlite");
        Sql(places, CurrentPlaces);
        Sql(icons, """
            CREATE TABLE moz_icons (id INTEGER PRIMARY KEY, icon_url TEXT NOT NULL, width INTEGER);
            CREATE TABLE moz_pages_w_icons (id INTEGER PRIMARY KEY, page_url TEXT NOT NULL, page_url_hash INTEGER);
            CREATE TABLE moz_icons_to_pages (page_id INTEGER NOT NULL, icon_id INTEGER NOT NULL, PRIMARY KEY (page_id, icon_id),
                FOREIGN KEY (page_id) REFERENCES moz_pages_w_icons ON DELETE CASCADE, FOREIGN KEY (icon_id) REFERENCES moz_icons ON DELETE CASCADE);
            INSERT INTO moz_icons VALUES (1, 'https://secret.example/favicon.ico', 16);
            INSERT INTO moz_pages_w_icons VALUES (1, 'https://secret.example/page', 0);
            INSERT INTO moz_icons_to_pages VALUES (1, 1);
            """);
        var plan = Plan(sb, FirefoxItems.History | FirefoxItems.Compact);
        Assert.All(plan.Actions, a => Assert.Equal("firefox.exe", a.BlockedBy));
        Assert.Empty(Executor(sb).Execute(plan.Actions).Failed);

        foreach (var (db, table) in new[] { places, icons }.SelectMany(db =>
                     Scalar(db, "SELECT group_concat(name) FROM sqlite_master WHERE type = 'table'")!.ToString()!.Split(',').Select(t => (db, t))))
        {
            using var c = Sqlite.Open(db, readOnly: true);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT * FROM " + Sqlite.Quote(table);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                for (int i = 0; i < r.FieldCount; i++)
                    Assert.DoesNotContain("secret", r.GetValue(i).ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain("secret.example", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(places)));     // nor in the free pages (VACUUM)
        Assert.Equal("2,3", Scalar(places, "SELECT group_concat(id) FROM (SELECT id FROM moz_places ORDER BY id)"));
        Assert.Equal("0|0|-", Scalar(places, "SELECT visit_count || '|' || typed || '|' || ifnull(last_visit_date, '-') FROM moz_places WHERE id = 2"));
        Assert.Equal(1L, Scalar(places, "SELECT COUNT(*) FROM moz_bookmarks"));
        Assert.Equal("kept.example", Scalar(places, "SELECT group_concat(host) FROM moz_origins"));
        Assert.False(FirefoxCleaner.PlacesHasHistory(places));
        Assert.DoesNotContain(Plan(sb, FirefoxItems.History).Actions, a => a is SqlBatchAction);       // nothing left to offer
    }

    [Fact]
    public void Erasing_passwords_includes_Firefoxs_own_copy_of_them()
    {
        using var sb = new Sandbox();
        var profile = Profile(sb);
        foreach (var f in new[] { "logins.json", "logins-backup.json", "key4.db" }) File.WriteAllText(Path.Combine(profile, f), "{}");
        Assert.Equal(["logins-backup.json", "logins.json"],
            Plan(sb, FirefoxItems.Passwords).Actions.Select(a => Path.GetFileName(a.Target)).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void A_browser_started_after_the_analysis_is_left_alone()
    {
        using var sb = new Sandbox();
        var places = Path.Combine(Profile(sb), "places.sqlite");
        Sql(places, CurrentPlaces);
        var plan = Plan(sb, FirefoxItems.History);
        var res = Executor(sb, new Processes(exe => exe == "firefox.exe")).Execute(plan.Actions);
        Assert.Equal(0, res.Succeeded);
        Assert.False(res.Cancelled);
        Assert.Equal(plan.Actions.Count, res.Failed.Count);
        Assert.All(res.Failed, f => Assert.Equal(HistoryExecutor.BrowserRunning, f.Reason));
        Assert.Equal(2L, Scalar(places, "SELECT COUNT(*) FROM moz_historyvisits"));
        Assert.Equal(plan.Actions.Count, OperationJournal.Read(res.JournalPath).Count(e => !e.Success && e.Error == HistoryExecutor.BrowserRunning));

        var noted = Plan(sb, FirefoxItems.History, new Processes(_ => true));                        // running at the analysis: only a note
        Assert.Empty(noted.Actions);
        Assert.Contains(noted.Notes, n => n.Code == "browser-running");
    }
}
