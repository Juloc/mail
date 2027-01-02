using Base.Data;
using Mail.Data.Mailbox;
using Mail.Reading;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>The scam check and the sender of an opened mail (DECISIONS 75). Made-up addresses only.</summary>
public sealed class SenderTests
{
    private const string Good = "mx.google.com; dkim=pass header.i=@example.com header.s=a; dmarc=pass (p=REJECT) header.from=example.com";
    private const string Forged = "mx.google.com; dmarc=fail header.from=example.com";
    private const string Shop = "Shop <news@example.com>";
    private const string Warning = "Diese Mail wirkt verdächtig. Schau dir den Absender an, bevor du etwas anklickst.";

    private static string Entry(string page) => page[page.IndexOf("split-entry", StringComparison.Ordinal)..];

    // one plain-text mail, as the mailbox gives it, opened
    private static async Task<string> OpenAsync(string folder, string from, string? authentication)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Check");
        a.Server.Folders.Add(new MailFolder("[Gmail]/Spam", "Spam", "junk", 0));
        var mail = a.Server.InThread("th", folder, from, "A parcel", "please pay the fee", seen: true);
        a.Server.Body(mail, "please pay the fee", null);
        if (authentication is not null) a.Server.Authentication[mail.GmailId] = authentication;
        await kit.SyncAsync(a);
        return Entry(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
    }

    [Fact]
    public async Task A_plain_mail_of_an_unconfirmed_sender_warns() => Assert.Contains(Warning, await OpenAsync("INBOX", Shop, null));

    [Fact]
    public async Task A_plain_mail_of_a_confirmed_sender_does_not_warn()
    {
        var page = await OpenAsync("INBOX", Shop, Good);
        Assert.DoesNotContain(Warning, page);
    }

    [Fact]
    public async Task A_plain_mail_in_spam_warns() => Assert.Contains(Warning, await OpenAsync("[Gmail]/Spam", Shop, Good));

    [Fact]
    public async Task A_mail_the_person_sent_never_warns_()
    {
        var page = await OpenAsync("[Gmail]/Sent Mail", "me@example.com", null);
        Assert.DoesNotContain(Warning, page);
    }

    [Fact]
    public async Task A_mail_of_which_only_the_head_is_known_has_no_warning()
    {
        await using var kit = await ReadingKit.StartAsync(new ReadLimits(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        var a = await kit.PersonAsync("Anna Head");
        var mail = a.Server.InThread("th", "INBOX", Shop, "Slow", "only the first words", seen: true);
        await kit.SyncAsync(a);
        a.Server.Delay = TimeSpan.FromSeconds(3);

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        Assert.Contains("only the first words", page);
        Assert.DoesNotContain(Warning, page);
    }

    [Theory]
    [InlineData(Good, false, true, SenderProof.Confirmed)]
    [InlineData(null, false, true, SenderProof.Unconfirmed)]
    [InlineData(Forged, false, true, SenderProof.Forged)]
    [InlineData(Good, false, false, SenderProof.Unknown)]
    [InlineData(Forged, false, false, SenderProof.Unknown)]
    [InlineData(Good, true, true, SenderProof.None)]
    public void The_proof_of_a_sender(string? authentication, bool own, bool gmail, SenderProof proof) => Assert.Equal(proof, SenderAddress.ProofOf(Shop, authentication, own, gmail));
}
