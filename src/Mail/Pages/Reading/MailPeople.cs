using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Places;

namespace Mail.Reading;

/// <summary>
/// Every person of one mail with the full address, inside the row under its head (DECISIONS 75): from, to, cc. The sender's address can be copied, and under it stands whether the sender is proven, a warning for foreign
/// letters and the way to all mails of the address. <paramref name="anchor"/> is the id the names in the head link to.
/// </summary>
internal sealed class MailPeople(ShownMail mail, string anchor) : IComponent
{
    public void Write(ref Html h)
    {
        List<(string, IComponent)> facts = [("mail.people.from", new From(mail))];
        if (mail.To.Count > 0) facts.Add(("mail.people.to", new Recipients(mail.To)));
        if (mail.Cc.Count > 0) facts.Add(("mail.cc", new Recipients(mail.Cc)));
        h.Open(Tag.Div); h.Set(Attr.Id, anchor);
        new Facts([.. facts]).Write(ref h);
        h.Close(Tag.Div);
    }

    // the name (when there is one) and the address of one person
    private static (string Name, string Address) Of(string line)
    {
        var name = Shown.Of(SenderName.Of(line));
        var address = Shown.Of(ComposeChecks.AddressOf(line));
        return (string.Equals(name, address, StringComparison.OrdinalIgnoreCase) ? "" : name, address);
    }

    private static void Line(ref Html h, string text)
    {
        h.Open(Tag.Div); h.Text(text); h.Close(Tag.Div);
    }

    private sealed class From(ShownMail mail) : IComponent
    {
        public void Write(ref Html h)
        {
            var (name, address) = Of(mail.From);
            if (name.Length > 0) Line(ref h, name);
            if (address.Length == 0) return;
            new CopyText(address, "mail.people.copy").Write(ref h);
            // judged as it came, not as it is shown: what is taken out for display is a foreign letter too
            var real = SenderAddress.RealForm(SenderAddress.DomainOf(mail.From));
            if (real is not null)
            {
                h.Open(Tag.Div); h.T("mail.people.lookalike"); h.Close(Tag.Div);
                if (real.Length > 0) Line(ref h, real);
            }
            // the proof names the real form: a proven look-alike domain is still a look-alike
            Proof(ref h, real is { Length: > 0 } ? real : Shown.Of(SenderAddress.DomainOf(mail.From)) is { Length: > 0 } domain ? domain : address);
            new LinkButton("/?q=" + Uri.EscapeDataString(address), "mail.people.all", ButtonKind.Quiet) { IconName = Ic.Search }.Write(ref h);
        }

        private void Proof(ref Html h, string domain)
        {
            var key = mail.Proof switch
            {
                SenderProof.Confirmed => "mail.people.confirmed",
                SenderProof.Unconfirmed => "mail.people.unconfirmed",
                SenderProof.Forged => "mail.people.forged",
                SenderProof.Unknown => "mail.people.unknown",
                _ => null,
            };
            if (key is null) return;
            h.Open(Tag.Div); h.T(key, "domain", domain); h.Close(Tag.Div);
        }
    }

    private sealed class Recipients(IReadOnlyList<string> lines) : IComponent
    {
        public void Write(ref Html h)
        {
            foreach (var line in lines)
            {
                var (name, address) = Of(line);
                h.Open(Tag.Div);
                if (name.Length > 0)
                {
                    h.Text(name); h.Gap();
                    h.Open(Tag.Span); h.Class("muted"u8); h.Class("small"u8); h.Text(address); h.Close(Tag.Span);
                }
                else h.Text(address);
                h.Close(Tag.Div);
            }
        }
    }
}
