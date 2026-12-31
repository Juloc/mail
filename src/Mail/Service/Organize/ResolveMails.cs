using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;

namespace Mail.Organize;

/// <summary>
/// Where the mails of a conversation lie, for the reading page's actions: from Mail's copy, asked at the moment of the step, and for a mail no folder of the copy holds the mailbox's All Mail (on Gmail: archived) or, on
/// another server, its folders one after another.
/// Only the caller's own account; the step itself then finds each mail by its id on the server (<see cref="Organizer"/>).
/// </summary>
[NoTool("the reading page's own helper; the AI names mails by folder and id")]
public sealed class ResolveMails(IServiceProvider services) : Service<ConversationMails, IReadOnlyList<PlacedMail>>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override Error? Validate(ConversationMails input) =>
        input.Ids is null || input.Ids.Count is 0 or > ConversationMails.Max || input.Ids.Any(i => i is not { Length: > 0 and <= MailSelection.MaxId } || i.Any(char.IsControl))
            ? Error.Invalid("organize.rows", "Choose between 1 and 100 mails.") : null;

    protected override async ValueTask<Result<IReadOnlyList<PlacedMail>>> Run(Call<ConversationMails> c)
    {
        if ((await c.Sql.QueryAsync("select 1 from mail_account where owner_id = $1 and id = $2", static r => r.GetInt32(0), c.Ct, c.UserId, c.In.Account)).Count == 0) return MailAccess.AccountNotFound;
        var ids = c.In.Ids.Distinct(StringComparer.Ordinal).ToArray();
        var rows = await c.Sql.QueryAsync("""
            select h.gmail_id, h.folder_id, s.role
            from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
            where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = any($3)
            """, static r => (Id: r.GetString(0), Placing: new MailPlacing(r.GetString(1), r.GetString(2))), c.Ct, c.UserId, c.In.Account, ids);
        var places = ids.ToDictionary(i => i, i => rows.Where(r => r.Id == i && PlacedMail.Holds(r.Placing.Role)).Select(r => r.Placing).ToList(), StringComparer.Ordinal);
        if (places.Values.Any(p => p.Count == 0))
        {
            try
            {
                await using var server = await MailAccess.OpenAsync(services, c.UserId, c.In.Account, c.Ct);
                if (server is null) return MailAccess.NotConnected;
                if (server.IsGmail)
                {
                    if (await Organizer.FolderOfRoleAsync(server, "all", c.Ct) is { } all)
                        foreach (var none in places.Values.Where(p => p.Count == 0)) none.Add(new MailPlacing(all, "all"));
                }
                else
                    foreach (var (folder, role) in (await server.RolesAsync(c.Ct)).Where(r => PlacedMail.Holds(r.Value)).OrderBy(r => r.Key, StringComparer.Ordinal))
                    {
                        string[] lost = [.. places.Where(p => p.Value.Count == 0).Select(p => p.Key)];
                        if (lost.Length == 0) break;
                        foreach (var id in (await server.FindAsync(folder, lost, c.Ct)).Keys) places[id].Add(new MailPlacing(folder, role));
                    }
            }
            catch (MailServerException) { return Organizer.ServerFailed; }
        }
        return ids.Select(i => new PlacedMail(i, places[i])).ToList();
    }
}
