using System.Text.Json;
using Mail.Data.Mailbox;

namespace Mail.Outbox;

/// <summary>How a mail waits in <c>mail_outbox</c>: the json holds the mail with the names and types of its files but not their contents; the contents are the array of bytes in the same order.</summary>
public static class OutboxPayload
{
    public static (string Json, byte[][] Files) Pack(OutgoingMail mail) =>
        (JsonSerializer.Serialize(mail with { Files = [.. mail.Files.Select(f => new OutgoingFile(f.Name, f.ContentType, []))] }), [.. mail.Files.Select(f => f.Data)]);

    public static OutgoingMail Unpack(string json, byte[][] files)
    {
        var mail = JsonSerializer.Deserialize<OutgoingMail>(json) ?? throw new InvalidOperationException("The outbox row holds no mail.");
        return mail with { Files = [.. mail.Files.Select((f, i) => f with { Data = files[i] })] };
    }
}
