namespace Mail.Data.Mailbox;

/// <summary>A mailbox at Gmail: the servers are these and a person never types a host or a port for it.</summary>
public static class Gmail
{
    public const string ImapHost = "imap.gmail.com";
    public const int ImapPort = 993;
    public const string SmtpHost = "smtp.gmail.com";
    public const int SmtpPort = 465;

    /// <summary>The details of an account at Gmail: the name and address of the person, the fixed servers.</summary>
    public static AccountDetails Details(string name, string address, string cleanup = Cleanup.Off, string couponFolder = "", bool couponPromos = false) =>
        new(name, address, ImapHost, ImapPort, SmtpHost, SmtpPort, cleanup, couponFolder, couponPromos);
}
