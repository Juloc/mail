using System.Net;
using Mail.Places;
using Mail.Reading;
using Mail.Tidy;

namespace Mail.Tests.Inbox;

public sealed class SuggestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("un", "unread")]
    [InlineData("Neu", "unread")]
    [InlineData("stern", "starred")]
    [InlineData("anh", "attachments")]
    [InlineData("letzte w", "week")]
    public void A_word_that_begins_a_filters_name_suggests_it(string typed, string filter) =>
        Assert.Contains(filter, SuggestedFilters.Matching(typed, key => key switch
        {
            "mail.suggest.words.unread" => "ungelesen, neu",
            "mail.suggest.words.starred" => "markiert, stern",
            "mail.suggest.words.attachments" => "anhang, datei",
            _ => "letzte woche, woche",
        }));

    [Fact]
    public void One_letter_and_any_other_word_suggest_no_filter()
    {
        Assert.Empty(SuggestedFilters.Matching("u", _ => "unread"));
        Assert.Empty(SuggestedFilters.Matching("xyz", _ => "unread"));
    }

    [Fact]
    public async Task People_and_mails_come_from_the_own_copy_only()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var olga = await h.AddAsync("Olga");
        h.Server.Add("INBOX", "Lena Muster <lena@example.com>", "Yearly bill muster", "y");
        await using (var server = (await h.Factory.OpenAsync(mia.Id, mia.Account, Ct))!)
            await h.Svc<Mail.Sync.SyncRound>().RunAsync(mia.Id, mia.Account, server, Ct);

        async Task<string> Ask(Person who)
        {
            var response = await h.Kit.Client.SendAsync(h.Kit.Get("/mail/suggest?q=muster", who.Session), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        }

        var own = await Ask(mia);
        Assert.Contains("lena@example.com", own);
        Assert.Contains("Yearly bill", own);
        Assert.DoesNotContain("lena@example.com", await Ask(olga));
        Assert.DoesNotContain("Yearly bill", await Ask(olga));
    }
}
