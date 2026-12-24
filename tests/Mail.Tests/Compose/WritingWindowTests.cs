using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Base.Data;
using Base.Ui;
using Mail.Data.Mailbox;
using Mail.Sync;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Compose;

/// <summary>
/// Writing a mail is a window over the app (the owner's wish of 22 Dec): open, save, move through the app, one at a time, send, close, throw away, and the page <c>/compose</c> as before. Every step here is a plain form post,
/// which is what a browser without script sends. Made-up mail only (SEC-06).
/// </summary>
public sealed partial class WritingWindowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("name=\"_token\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    [GeneratedRegex("name=\"wkey\" value=\"([^\"]+)\"")]
    private static partial Regex Key();

    private sealed class Rig : IAsyncDisposable
    {
        public required ToolHarness H { get; init; }
        public required Person Mia { get; init; }
        public string Cookie = "";
        private string _token = "";

        public static async Task<Rig> StartAsync(string name = "Mia")
        {
            var h = await ToolHarness.StartAsync(background: false);
            var rig = new Rig { H = h, Mia = await h.AddAsync(name) };
            rig.Cookie = h.Kit.Get("/", rig.Mia.Session).Headers.GetValues("Cookie").Single();
            return rig;
        }

        public async Task SyncAsync(Guid owner, Guid account)
        {
            await using var server = (await H.Factory.OpenAsync(owner, account, Ct))!;
            await H.Svc<SyncRound>().RunAsync(owner, account, server, Ct);
        }

        public async Task<HttpResponseMessage> GetAsync(string url, Person? who = null)
        {
            var request = H.Kit.Get(url, (who ?? Mia).Session);
            if (who is null) { request.Headers.Remove("Cookie"); request.Headers.Add("Cookie", Cookie); }
            var response = await H.Kit.Client.SendAsync(request, Ct);
            Keep(response);
            return response;
        }

        public async Task<string> PageAsync(string url, Person? who = null)
        {
            var response = await GetAsync(url, who);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        }

        // the cookies a browser would keep (the window's state, the toast)
        private void Keep(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var set)) return;
            var jar = Cookie.Split("; ").Select(c => c.Split('=', 2)).ToDictionary(c => c[0], c => c[1]);
            foreach (var line in set)
            {
                var pair = line.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0) jar.Remove(pair[0]); else jar[pair[0]] = pair[1];
            }
            Cookie = string.Join("; ", jar.Select(c => c.Key + "=" + c.Value));
        }

        public async Task<HttpResponseMessage> PostAsync(string url, IEnumerable<(string, string)> fields, (string Name, byte[] Data)[]? files = null, Person? who = null, bool save = false)
        {
            if (_token.Length == 0 || who is not null) _token = Token().Match(await PageAsync("/compose", who)).Groups[1].Value;
            var content = new MultipartFormDataContent { { new StringContent(_token), "_token" } };
            foreach (var (name, value) in fields) content.Add(new StringContent(value), name);
            foreach (var (name, data) in files ?? [])
            {
                var file = new ByteArrayContent(data);
                file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Add(file, "wfiles", name);
            }
            if (who is not null) _token = "";
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            request.Headers.Add("Cookie", who is null ? Cookie : H.Kit.Get("/", who.Session).Headers.GetValues("Cookie").Single());
            request.Headers.Add("Origin", "http://localhost");
            if (save) request.Headers.Add(FloatWindows.SaveHeader, "1");
            var response = await H.Kit.Client.SendAsync(request, Ct);
            if (who is null) Keep(response);
            return response;
        }

        public Task<HttpResponseMessage> OpenAsync(string link = "/compose", string next = "/") => PostAsync("/compose/open" + (link.Contains('?') ? link[link.IndexOf('?')..] : ""), [("next", next)]);

        public async Task<string> KeyAsync() => Key().Match(await PageAsync("/")).Groups[1].Value;

        public static (string, string)[] Fields(string key, string to = "", string subject = "", string text = "", string next = "/") =>
            [("wkey", key), ("wnext", next), ("wto", to), ("wcc", ""), ("wbcc", ""), ("wsubject", subject), ("wtext", text)];

        public Task<long> RowsAsync(string table) => H.Data.Write.ScalarAsync<long>($"select count(*) from {table} where owner_id = $1", Ct, Mia.Id);

        public async ValueTask DisposeAsync() => await H.DisposeAsync();
    }

    [Fact]
    public async Task The_window_stands_on_every_page_of_its_person_and_of_no_one_else()
    {
        await using var rig = await Rig.StartAsync();
        Assert.DoesNotContain("<b-window", await rig.PageAsync("/"));
        Assert.Equal(HttpStatusCode.SeeOther, (await rig.OpenAsync(next: "/sent")).StatusCode);

        foreach (var url in new[] { "/", "/sent", "/trash", "/accounts", "/settings", "/?sort=from&dir=asc" })
        {
            var page = await rig.PageAsync(url);
            Assert.True(page.Contains("<b-window", StringComparison.Ordinal) && page.Contains("id=\"compose-window\"", StringComparison.Ordinal), url);
            Assert.Contains("name=\"wto\"", page);
        }
        // the page of its own has the form itself, no window over it
        Assert.DoesNotContain("<b-window", await rig.PageAsync("/compose"));

        var olga = await rig.H.AddAsync("Olga");
        var hers = await rig.PageAsync("/", olga);
        Assert.DoesNotContain("<b-window", hers);
        // and her post with the key of Mia's window changes nothing
        var key = await rig.KeyAsync();
        await rig.PostAsync("/compose?w=save", Rig.Fields(key, subject: "Olga was here"), who: olga);
        await rig.PostAsync("/compose?w=send", Rig.Fields(key, "a@example.com"), who: olga);
        Assert.Equal(1, await rig.RowsAsync("mail_writing"));
        Assert.DoesNotContain("Olga was here", await rig.PageAsync("/"));
        Assert.Equal(0, await rig.RowsAsync("mail_outbox"));
    }

    [Fact]
    public async Task Typing_is_kept_and_the_states_small_and_full_are_remembered()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        var key = await rig.KeyAsync();
        Assert.Contains("data-state=\"open\"", await rig.PageAsync("/"));

        var saved = await rig.PostAsync("/compose?w=save", Rig.Fields(key, "anna@example.com", "Hallo", "Erste Zeile\r\nZweite"), save: true);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        var page = await rig.PageAsync("/sent");
        Assert.Contains("value=\"anna@example.com\"", page);
        Assert.Contains("Erste Zeile\nZweite", page.Replace("\r\n", "\n"));

        foreach (var state in new[] { "small", "full", "open" })
        {
            await rig.PostAsync("/window", [("state", state), ("key", key.Replace("-", "")), ("next", "/")]);
            Assert.Contains($"data-state=\"{state}\"", await rig.PageAsync("/trash"));
        }
    }

    [Fact]
    public async Task A_second_mail_keeps_the_first_as_a_draft_and_says_so_and_an_untouched_one_just_goes()
    {
        await using var rig = await Rig.StartAsync();
        rig.H.Server.Add("INBOX", "Ben <ben@example.com>", "Frage", "Kommst du?");
        await rig.SyncAsync(rig.Mia.Id, rig.Mia.Account);
        var id = rig.H.Server.Mails[0].GmailId;
        var reply = $"/compose?account={rig.Mia.Account:D}&mail={id}&mode=reply";

        await rig.OpenAsync();                                                   // an empty one
        await rig.OpenAsync(reply);                                               // takes its place, nothing to keep
        Assert.Empty(rig.H.Server.Drafts);
        var key = await rig.KeyAsync();
        var page = await rig.PageAsync("/");
        Assert.Contains("value=\"Ben <ben@example.com>\"", page);
        Assert.Contains("value=\"Re: Frage\"", page);
        Assert.Contains("> Kommst du?", page);

        await rig.OpenAsync(reply);                                               // the same link again: the same window
        Assert.Equal(key, await rig.KeyAsync());

        await rig.PostAsync("/compose?w=save", Rig.Fields(key, "ben@example.com", "Re: Frage", "Ja, gern"), save: true);
        var opened = await rig.OpenAsync();
        Assert.Equal("Ja, gern", Assert.Single(rig.H.Server.Drafts).Text);
        Assert.Contains("angefangene Mail liegt jetzt", WebUtility.HtmlDecode(await (await rig.GetAsync("/")).Content.ReadAsStringAsync(Ct)).Replace("Die erste", "die erste"), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(key, await rig.KeyAsync());
        Assert.Equal(1, await rig.RowsAsync("mail_writing"));
    }

    [Fact]
    public async Task Senden_puts_one_mail_into_the_outbox_closes_the_window_and_Undo_brings_it_back()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync(next: "/sent");
        var key = await rig.KeyAsync();

        // a wrong address: the window stays and says so, nothing goes out
        await rig.PostAsync("/compose?w=send", Rig.Fields(key, "no address", "Hallo", "Text", "/sent"));
        Assert.Equal(0, await rig.RowsAsync("mail_outbox"));
        Assert.Contains("Eine Adresse stimmt nicht.", await rig.PageAsync("/sent"));

        var sent = await rig.PostAsync("/compose?w=send", Rig.Fields(key, "anna@example.com", "Hallo", "Ein Gruß", "/sent?sort=from&dir=asc"), [("a.txt", [1, 2, 3])]);
        Assert.Equal(HttpStatusCode.SeeOther, sent.StatusCode);
        Assert.Equal("/sent?sort=from&dir=asc", sent.Headers.Location!.OriginalString);
        var again = await rig.PostAsync("/compose?w=send", Rig.Fields(key, "anna@example.com", "Hallo", "Ein Gruß", "/sent"));          // a double click
        Assert.Equal(1, await rig.RowsAsync("mail_outbox"));
        Assert.Equal(0, await rig.RowsAsync("mail_writing"));
        var page = await rig.PageAsync("/sent");
        Assert.DoesNotContain("<b-window", page);
        Assert.Contains("Gesendet", page);

        var id = await rig.H.Data.Write.ScalarAsync<Guid>("select id from mail_outbox where owner_id = $1", Ct, rig.Mia.Id);
        await rig.PostAsync($"/compose/{id}/undo", []);
        Assert.Equal(0, await rig.RowsAsync("mail_outbox"));
        page = await rig.PageAsync("/");
        Assert.Contains("value=\"Hallo\"", page);
        Assert.Contains("a.txt", page);

        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "anna@example.com", "Hallo", "Ein Gruß"));
        Assert.Equal(1, await rig.H.SendDueAsync());
        var mail = Assert.Single(rig.H.Server.Sent);
        Assert.Equal("Ein Gruß", mail.Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(mail.Files).Data);
    }

    [Fact]
    public async Task Closing_saves_a_draft_only_when_something_was_typed()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        await rig.PostAsync("/compose?w=close", Rig.Fields(await rig.KeyAsync()));
        Assert.Empty(rig.H.Server.Drafts);
        Assert.Equal(0, await rig.RowsAsync("mail_writing"));

        await rig.OpenAsync();
        // the browser's close button sends "next" beside the form's own field: it leads back to that one page
        var shut = await rig.PostAsync("/compose?w=close", [.. Rig.Fields(await rig.KeyAsync(), subject: "Angefangen", next: "/sent"), ("next", "/sent")]);
        Assert.Equal("/sent", shut.Headers.Location!.OriginalString);
        Assert.Equal("Angefangen", Assert.Single(rig.H.Server.Drafts).Subject);
        Assert.Equal(0, await rig.RowsAsync("mail_writing"));
        Assert.DoesNotContain("<b-window", await rig.PageAsync("/"));
    }

    [Fact]
    public async Task Verwerfen_asks_when_something_was_typed()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        var key = await rig.KeyAsync();
        await rig.PostAsync("/compose?w=discard", Rig.Fields(key));               // nothing typed: gone at once
        Assert.Equal(0, await rig.RowsAsync("mail_writing"));

        await rig.OpenAsync();
        key = await rig.KeyAsync();
        var asked = await rig.PostAsync("/compose?w=discard", Rig.Fields(key, subject: "Wichtig"));
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var page = WebUtility.HtmlDecode(await asked.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain("<b-window", page);
        Assert.Equal(1, await rig.RowsAsync("mail_writing"));

        // what a browser posts with the question's button: the fields inside its form, and nothing beside it
        var form = Regex.Match(page, "<form[^>]*id=\"confirm-form\".*?</form>", RegexOptions.Singleline).Value;
        var fields = Regex.Matches(form, "<input[^>]*>").Select(i => (Name: Regex.Match(i.Value, "name=\"([^\"]*)\"").Groups[1].Value, Value: Regex.Match(i.Value, "value=\"([^\"]*)\"").Groups[1].Value))
            .Where(f => f.Name is "sure" or "wkey" or "wnext").ToArray();
        Assert.Equal(3, fields.Length);
        await rig.PostAsync("/compose?w=discard", fields);
        Assert.Equal(0, await rig.RowsAsync("mail_writing"));
        Assert.Empty(rig.H.Server.Drafts);
    }

    [Fact]
    public async Task A_forwarded_mail_takes_its_files_along_in_the_window_and_on_the_page()
    {
        await using var rig = await Rig.StartAsync();
        rig.H.Server.Add("INBOX", "Ben <ben@example.com>", "Plan", "Hier der Plan.");
        var id = rig.H.Server.Mails[0].GmailId;
        rig.H.Server.Files[id] = [new ThreadFile("2", "Plan.pdf", "application/pdf", 3), new ThreadFile("3", "Foto.jpg", "image/jpeg", 2)];
        rig.H.Server.FileData[(id, "2")] = [9, 8, 7];
        rig.H.Server.FileData[(id, "3")] = [5, 4];
        await rig.SyncAsync(rig.Mia.Id, rig.Mia.Account);
        var link = $"/compose?account={rig.Mia.Account:D}&mail={id}&mode=forward";

        await rig.OpenAsync(link);
        var page = await rig.PageAsync("/");
        Assert.Contains("Plan.pdf", page);
        Assert.Contains("Foto.jpg", page);
        // the second unticked: it does not go
        await rig.PostAsync("/compose?w=send", [.. Rig.Fields(await rig.KeyAsync(), "anna@example.com", "Fwd: Plan", "siehe unten"), ("wkept", "3:Plan.pdf"), ("wkept", "2:Foto.jpg"), ("wfiles.keep", "3:Plan.pdf")]);
        Assert.Equal(1, await rig.H.SendDueAsync());
        var file = Assert.Single(Assert.Single(rig.H.Server.Sent).Files);
        Assert.Equal(("Plan.pdf", "9,8,7"), (file.Name, string.Join(',', file.Data)));

        // without script the page /compose carries them too
        page = await rig.PageAsync(link);
        Assert.Contains("Foto.jpg", page);
        Assert.DoesNotContain("Anhänge der Mail werden nicht mitgesendet", page);
        var sent = await rig.PostAsync(link, [("act", "send"), ("to", "anna@example.com"), ("subject", "Fwd: Plan"), ("text", "beide"), ("carried", "1"), ("files.keep", "0"), ("files.keep", "1")]);
        Assert.Equal(HttpStatusCode.SeeOther, sent.StatusCode);
        Assert.Equal(1, await rig.H.SendDueAsync());
        Assert.Equal(["Plan.pdf", "Foto.jpg"], rig.H.Server.Sent[^1].Files.Select(f => f.Name));
    }

    [Fact]
    public async Task A_draft_opens_in_the_window_and_sending_it_takes_the_old_draft_out_of_the_drafts()
    {
        await using var rig = await Rig.StartAsync();
        rig.H.Server.Add("[Gmail]/Drafts", "Mia <mia@example.com>", "Halb fertig", "Der Anfang");
        var draft = rig.H.Server.Mails[0];
        var body = rig.H.Server.Bodies[(draft.FolderId, draft.Uid)];
        rig.H.Server.Bodies[(draft.FolderId, draft.Uid)] = body with { To = ["anna@example.com"] };
        await rig.SyncAsync(rig.Mia.Id, rig.Mia.Account);

        var list = await rig.PageAsync("/drafts");
        var link = $"/compose?account={rig.Mia.Account:D}&draft={draft.GmailId}";
        Assert.Contains($"href=\"{link}#row-", list);
        await rig.OpenAsync(link, "/drafts");
        var page = await rig.PageAsync("/drafts");
        Assert.Contains("value=\"Halb fertig\"", page);
        Assert.Contains("value=\"anna@example.com\"", page);
        Assert.Contains("Der Anfang", page);

        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "anna@example.com", "Halb fertig", "Der Anfang und das Ende"));
        Assert.Contains(rig.H.Server.Moves, m => m.Folder == "[Gmail]/Drafts" && m.Target == "[Gmail]/Trash");
        Assert.Equal(1, await rig.H.SendDueAsync());
        Assert.Equal("Der Anfang und das Ende", Assert.Single(rig.H.Server.Sent).Text);
    }

    [Fact]
    public async Task The_address_field_suggests_people_of_the_own_mail_only_at_most_eight()
    {
        await using var rig = await Rig.StartAsync();
        for (var i = 0; i < 12; i++) rig.H.Server.Add("INBOX", $"Person {i} <person{i}@example.com>", "x", "y");
        rig.H.Server.Add("[Gmail]/Sent Mail", "Mia <mia@example.com>", "to someone", "y");
        var sentMail = rig.H.Server.Mails.Single(m => m.Subject == "to someone");
        rig.H.Server.Mails[rig.H.Server.Mails.IndexOf(sentMail)] = sentMail with { To = "Receiver Muster <receiver@example.com>\nmia@example.com" };
        await rig.SyncAsync(rig.Mia.Id, rig.Mia.Account);

        var eight = await rig.PageAsync("/compose/people?q=person");
        Assert.Equal(8, Regex.Matches(eight, "<option").Count);
        var receiver = await rig.PageAsync("/compose/people?q=muster");
        Assert.Contains("value=\"receiver@example.com\"", receiver);
        Assert.Contains("Receiver Muster", receiver);
        Assert.DoesNotContain("value=\"mia@example.com\"", await rig.PageAsync("/compose/people?q=mia"));
        Assert.DoesNotContain("<option", await rig.PageAsync("/compose/people?q=%25"));

        var olga = await rig.H.AddAsync("Olga");
        Assert.DoesNotContain("<option", await rig.PageAsync("/compose/people?q=person", olga));
        Assert.DoesNotContain("<option", await rig.PageAsync("/compose/people?q=muster", olga));
    }

    [Fact]
    public async Task A_page_with_the_window_keeps_its_budgets_and_a_viewer_has_none()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        foreach (var url in new[] { "/", "/sent", "/accounts" })
        {
            var response = await rig.GetAsync(url);
            var counts = response.Headers.GetValues("X-Base-Counts").Single();
            var budget = response.Headers.GetValues("X-Base-Budget").Single();
            int Read(string line, string name) => int.Parse(Regex.Match(line, name + @"=(\d+)").Groups[1].Value);
            Assert.True(Read(counts, "calls") <= Read(budget, "calls") && Read(counts, "trips") <= Read(budget, "trips"), url + " " + counts + " / " + budget);
        }
        // a viewer may not write: the post is refused and no window appears
        var viewer = await rig.H.AddAsync("Vera", "viewer");
        var post = new HttpRequestMessage(HttpMethod.Post, "/compose/open") { Content = new FormUrlEncodedContent([KeyValuePair.Create("next", "/")]) };
        post.Headers.Add("Cookie", rig.H.Kit.Get("/", viewer.Session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        post.Headers.Add("X-Base", "1");
        Assert.False((await rig.H.Kit.Client.SendAsync(post, Ct)).IsSuccessStatusCode);
        Assert.Equal(0, await rig.H.Data.Write.ScalarAsync<long>("select count(*) from mail_writing where owner_id = $1", Ct, viewer.Id));
        Assert.DoesNotContain("<b-window", await rig.PageAsync("/", viewer));
    }
}
