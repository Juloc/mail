using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail.Tests.Fakes;

// FETCH: the items MailKit asks for, and the parts of a mail by their section
public sealed partial class GmailImap
{
    /// <summary>A part of a made-up mail: its headers, its body as sent, and its parts when it is a multipart.</summary>
    private sealed record Part(string Type, string Subtype, string Headers, byte[] Body, IReadOnlyList<Part> Parts, string? Boundary = null, string? FileName = null)
    {
        public byte[] Whole => [.. Encoding.ASCII.GetBytes(Headers + "\r\n"), .. Content];
        public byte[] Content => Parts.Count == 0 ? Body : [.. Parts.SelectMany(p => (byte[])[.. Encoding.ASCII.GetBytes("--" + Boundary + "\r\n"), .. p.Whole, .. "\r\n"u8]), .. Encoding.ASCII.GetBytes("--" + Boundary + "--\r\n")];
    }

    private static Part Text(string subtype, string text) =>
        new("text", subtype, $"Content-Type: text/{subtype}; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n", Encoding.UTF8.GetBytes(text), []);

    private static Part Build(GmailMail m)
    {
        var shown = Text("plain", m.Text);
        if (m.Html is not null)
            shown = new Part("multipart", "alternative", "Content-Type: multipart/alternative; boundary=alt\r\n", [], [shown, Text("html", m.Html)], "alt");
        if (m.FileBytes == 0) return shown;
        var data = Encoding.ASCII.GetBytes(Convert.ToBase64String(new byte[m.FileBytes], Base64FormattingOptions.InsertLineBreaks));
        var file = new Part("application", "pdf", "Content-Type: application/pdf; name=paper.pdf\r\nContent-Disposition: attachment; filename=paper.pdf\r\nContent-Transfer-Encoding: base64\r\n", data, [], FileName: "paper.pdf");
        return new Part("multipart", "mixed", "Content-Type: multipart/mixed; boundary=mix\r\n", [], [shown, file], "mix");
    }

    private static string Head(GmailMail m, Part root) =>
        string.Concat(m.Authentication.Select(a => $"Authentication-Results: {a}\r\n")) + $"Date: {m.Arrived:ddd, dd MMM yyyy HH:mm:ss} +0000\r\nFrom: {m.From}\r\nTo: me@example.com\r\nSubject: {m.Subject}\r\nMessage-ID: <{m.MsgId}@example.com>\r\n" + (m.References is null ? "" : $"References: {m.References}\r\n") + "MIME-Version: 1.0\r\n" + root.Headers;

    private static string Address(string from)
    {
        var at = from.IndexOf('<');
        var (name, address) = at < 0 ? ("", from) : (from[..at].Trim(), from[(at + 1)..].TrimEnd('>'));
        var split = address.Split('@');
        return $"(({(name.Length == 0 ? "NIL" : Quote(name))} NIL {Quote(split[0])} {Quote(split.Length > 1 ? split[1] : "")}))";
    }

    private static string Envelope(GmailMail m)
    {
        var from = Address(m.From);
        return $"(\"{m.Arrived:ddd, dd MMM yyyy HH:mm:ss} +0000\" {Quote(m.Subject)} {from} {from} {from} ((NIL NIL \"me\" \"example.com\")) NIL NIL NIL \"<{m.MsgId}@example.com>\")";
    }

    private static string Structure(Part p)
    {
        if (p.Parts.Count > 0) return $"({string.Concat(p.Parts.Select(Structure))} \"{p.Subtype}\" (\"boundary\" \"{p.Boundary}\") NIL NIL NIL)";
        var basic = $"\"{p.Type}\" \"{p.Subtype}\"";
        if (p.FileName is { } name)
            return $"({basic} (\"name\" \"{name}\") NIL NIL \"base64\" {p.Body.Length} NIL (\"attachment\" (\"filename\" \"{name}\")) NIL NIL)";
        var lines = p.Body.Count(b => b == '\n') + 1;
        return $"({basic} (\"charset\" \"utf-8\") NIL NIL \"8bit\" {p.Body.Length} {lines} NIL NIL NIL NIL)";
    }

    private static byte[] Section(GmailMail m, string section)
    {
        var root = Build(m);
        if (section.Length == 0) return [.. Encoding.ASCII.GetBytes(Head(m, root) + "\r\n"), .. root.Content];
        if (section.StartsWith("HEADER", StringComparison.OrdinalIgnoreCase)) return Encoding.UTF8.GetBytes(Head(m, root) + "\r\n");
        if (section.Equals("TEXT", StringComparison.OrdinalIgnoreCase)) return root.Content;
        var part = root;
        var words = section.Split('.');
        var mime = words[^1].Equals("MIME", StringComparison.OrdinalIgnoreCase);
        foreach (var word in words)
        {
            if (!int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) break;
            if (part.Parts.Count == 0) break;          // "1" of a mail of one part is its body
            part = part.Parts[n - 1];
        }
        return mime ? Encoding.ASCII.GetBytes(part.Headers + "\r\n") : part.Content;
    }

    [GeneratedRegex(@"^BODY(?:\.PEEK)?\[([^\]]*)\](?:<(\d+)\.(\d+)>)?$", RegexOptions.IgnoreCase)]
    private static partial Regex BodyItem();

    private void Fetch(Session s, string rest, bool byUid, MemoryStream output)
    {
        var args = Tokens(rest);
        var items = args[1].StartsWith('(') ? Tokens(args[1][1..^1]) : [args[1]];
        lock (s.Box!)
        {
            var folder = s.Selected!;
            foreach (var uid in Set(s, args[0], byUid))
            {
                if (!folder.Mails.TryGetValue(uid, out var m)) continue;
                var seq = s.Seqs.BinarySearch(uid) + 1;
                output.Write(Encoding.ASCII.GetBytes($"* {seq} FETCH (UID {uid}"));
                Part? root = null;
                foreach (var item in items.Select(i => i.ToUpperInvariant() == i ? i : i))
                {
                    var name = item.ToUpperInvariant();
                    if (BodyItem().Match(item) is { Success: true } body)
                    {
                        var data = Section(m, body.Groups[1].Value);
                        var origin = "";
                        if (body.Groups[2].Success)
                        {
                            var from = Math.Min(int.Parse(body.Groups[2].Value, CultureInfo.InvariantCulture), data.Length);
                            var count = Math.Min(int.Parse(body.Groups[3].Value, CultureInfo.InvariantCulture), data.Length - from);
                            data = data[from..(from + count)];
                            origin = $"<{body.Groups[2].Value}>";
                        }
                        output.Write(Encoding.ASCII.GetBytes($" BODY[{body.Groups[1].Value}]{origin} {{{data.Length}}}\r\n"));
                        output.Write(data);
                        continue;
                    }
                    var value = name switch
                    {
                        "FLAGS" => "(" + string.Join(' ', new[] { m.Seen ? "\\Seen" : null, m.Starred ? "\\Flagged" : null }.Where(f => f is not null)) + ")",
                        "INTERNALDATE" => $"\"{m.Arrived:dd-MMM-yyyy HH:mm:ss} +0000\"",
                        "RFC822.SIZE" => Section(m, "").Length.ToString(CultureInfo.InvariantCulture),
                        "ENVELOPE" => Envelope(m),
                        "BODYSTRUCTURE" or "BODY" => Structure(root ??= Build(m)),
                        "X-GM-MSGID" => m.MsgId.ToString(CultureInfo.InvariantCulture),
                        "X-GM-THRID" => m.ThreadId.ToString(CultureInfo.InvariantCulture),
                        "X-GM-LABELS" => "(" + string.Join(' ', m.Labels.Where(l => l != folder.Name).Select(Label)) + ")",
                        _ => null,
                    };
                    if (value is not null) output.Write(Encoding.UTF8.GetBytes($" {name} {value}"));
                }
                output.Write(")\r\n"u8);
                if (!s.ReadOnly && items.Any(i => i.StartsWith("BODY[", StringComparison.OrdinalIgnoreCase))) m.Seen = true;
            }
        }
    }

    private static string Label(string folder) => folder switch
    {
        "INBOX" => "\"\\\\Inbox\"", GmailBox.Sent => "\"\\\\Sent\"", GmailBox.Important => "\"\\\\Important\"", GmailBox.Drafts => "\"\\\\Draft\"",
        GmailBox.Trash => "\"\\\\Trash\"", GmailBox.Spam => "\"\\\\Spam\"", _ => Quote(folder),
    };
}
