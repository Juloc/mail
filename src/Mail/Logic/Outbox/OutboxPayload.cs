using System.Text.Json;
using Mail.Data.Mailbox;

namespace Mail.Outbox;

/// <summary>How a mail waits in <c>mail_outbox</c>: the json holds the mail with the names and types of its files but not their contents; the contents are the array of bytes in the same order.</summary>
public static class OutboxPayload
{
    public static (string Json, byte[][] Files) Pack(OutgoingMail mail) =>
        (JsonSerializer.Serialize(mail with { Files = [.. mail.Files.Select(f => new OutgoingFile(f.Name, f.ContentType, []))] }), [.. mail.Files.Select(f => f.Data)]);

    /// <summary>The mail without the contents of its files (the names and types), or null for a row that cannot be read.</summary>
    public static OutgoingMail? Read(string json)
    {
        try { return JsonSerializer.Deserialize<OutgoingMail>(json) is { To: not null, Cc: not null, Bcc: not null, Subject: not null, Text: not null, Files: not null } mail ? mail : null; }
        catch (JsonException) { return null; }
    }

    public static OutgoingMail Unpack(string json, byte[][] files)
    {
        var mail = Read(json) ?? throw new InvalidOperationException("The outbox row holds no mail.");
        if (mail.Files.Count != files.Length) throw new InvalidOperationException("The outbox row holds other files than its mail names.");
        return mail with { Files = [.. mail.Files.Select((f, i) => f with { Data = files[i] })] };
    }
}
