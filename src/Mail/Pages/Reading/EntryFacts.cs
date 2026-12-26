namespace Mail.Reading;

/// <summary>What the quiet line under an opened mail's subject says: nothing that is plain. The count from two mails on, the account only when the person has several, the folders only when the mail is not in the inbox.</summary>
public static class EntryFacts
{
    /// <summary>One part of the line: a count of mails (&gt; 0), a folder by its role (a label by its name) or a name.</summary>
    public readonly record struct Fact(int Count = 0, string? Role = null, string Name = "");

    public static IReadOnlyList<Fact> Of(int mails, int accounts, string account, IReadOnlyList<(string Role, string Name)> folders, bool inInbox)
    {
        List<Fact> facts = [];
        if (mails > 1) facts.Add(new Fact(Count: mails));
        if (accounts > 1 && account.Length > 0) facts.Add(new Fact(Name: account));
        if (!inInbox) facts.AddRange(folders.Where(f => f.Role != "inbox").Select(f => new Fact(Role: f.Role, Name: f.Name)));
        return facts;
    }
}
