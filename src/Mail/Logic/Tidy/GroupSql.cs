using System.Globalization;
using Mail.Organize;

namespace Mail.Tidy;

/// <summary>
/// The one place that says which mails may be in a group (DECISIONS 64). Every reading of groups, senders and mails, and the choice of what the AI is asked about, starts with <see cref="With"/>, so a guard stands once and the AI
/// has no say in it. <c>$1</c> the owner, <c>$2</c> the cutoff (<see cref="Cutoff"/>).
/// <para>Never in <c>item</c>: mail of an account whose sent mail is not copied to its end (then nobody knows whom the person writes to); mail without a lasting id; mail that also lies in sent, drafts, trash or spam; starred mail;
/// mail of the last <see cref="Days"/> days; mail from an address the person wrote to (To and Cc of sent mail) or from the person's own; mail from a sender without List-Unsubscribe whom the person has answered; a bill without a word
/// that it is paid; a mail or sender the person said "no" to in that group.</para>
/// <para>The guards that compare with other mails are written so that the database reads the list of the other mails once (<c>not in</c>, <c>(... in ...) is true</c>, never a join): its guess of the sizes can be far off (a freshly
/// filled copy, a folder table too small to be counted), and a join chosen on such a guess took 25 seconds. The mails are grouped by their id byte by byte (<c>collate "C"</c>): sorting tens of thousands by a language's rules took much longer.</para>
/// <para><c>free</c> holds the mails past the guards that need no group (rules for a sender read it). Archive and folder targets are for mail in the inbox only: elsewhere it is filed already.</para>
/// <para><c>item</c> has one row per mail (account and id, whatever folders it is in) with <c>grp</c> null for a sort nobody judged yet (<c>judged_by</c>: rule or ai).</para>
/// </summary>
public static class GroupSql
{
    public const int Days = 14;

    /// <summary>What may still matter after <see cref="Days"/> days is old only after so many: an offer (many run for weeks), an appointment (many are weeks ahead) and a parcel whose mail does not say that it came.</summary>
    public const int LongDays = 60;

    /// <summary>What the List-Unsubscribe mark alone made a newsletter counts only of a sender with at least so many news in the copy, and at least twice as many news as mails about orders, contracts or the account.</summary>
    public const int Regular = 3;

    public static DateTimeOffset Cutoff(TimeProvider clock) => clock.GetUtcNow().AddDays(-Days);

    /// <summary>For rules on new mail: every guard holds but the age.</summary>
    public static DateTimeOffset AnyAge(TimeProvider clock) => clock.GetUtcNow().AddYears(100);

    private static string AddressOf(string line) => "lower(coalesce(substring(" + line + " from '<([^<>]*)>[^<>]*$'), btrim(" + line + ")))";

    private static string TrashByDefault => string.Join(", ", Groups.All.Where(g => Groups.DefaultTarget(g).Target == TargetKind.Trash).Select(g => "('" + g + "')"));

    /// <summary>The common start of the statements: it ends before the final <c>select</c>, which reads <c>item</c> (or <c>mail</c>, every mail of the accounts that count).</summary>
    public static readonly string With = string.Create(CultureInfo.InvariantCulture, $"""
        with ready as materialized (
            select s.account_id from mail_sync s where s.owner_id = $1 and s.role = 'sent' and s.complete
              and not exists (select 1 from mail_header h where h.owner_id = $1 and h.account_id = s.account_id and h.folder_id = s.folder_id and h.to_text is null)),
        sent as materialized (
            select h.account_id, h.thread_id, h.to_text
            from mail_header h join mail_sync s on s.owner_id = h.owner_id and s.account_id = h.account_id and s.folder_id = h.folder_id and s.role = 'sent'
            where h.owner_id = $1),
        written as materialized (
            select {AddressOf("l")} as address from sent, unnest(string_to_array(sent.to_text, chr(10))) as l
            union select lower(address) from mail_account where owner_id = $1),
        answered as materialized (
            select h.sender from mail_header h where h.owner_id = $1 and h.thread_id <> '' and ((h.account_id, h.thread_id) in (select account_id, thread_id from sent)) is true
            except
            select sender from mail_header where owner_id = $1 and unsub),
        mail as (
            select h.account_id, h.gmail_id collate "C" as gmail_id, min(h.sender) as sender, min(h.pattern) as pattern, min(h.thread_id) as thread_id, max(greatest(h.arrived, h.date)) as at,
                   bool_or(h.starred) as starred, bool_or((h.account_id, h.folder_id) in (select account_id, folder_id from mail_sync where owner_id = $1 and role in ('sent', 'drafts', 'trash', 'junk'))) as excluded,
                   coalesce(bool_or(h.unsub), false) as unsub, max(h.bill) as bill, max(h.signs) as signs, bool_and(h.seen) as seen, min(h.from_text) as from_text, min(h.row_id::text) as row_id, min(h.arrived) as arrived,
                   min(h.folder_id) filter (where h.folder_id = '{Organizer.Inbox}') as inbox_folder, min(h.folder_id) filter (where h.folder_id <> '{Organizer.Inbox}') as other_folder          -- the inbox has this one name (IMAP); what else is left here is a label
            from mail_header h
            where h.owner_id = $1 and h.gmail_id <> '' and h.account_id = any (array(select account_id from ready))
            group by h.account_id, h.gmail_id collate "C"),
        news as materialized (
            select m.account_id, m.sender from mail m where m.unsub and m.signs is not null group by m.account_id, m.sender
            having count(*) filter (where m.signs & {MailSigns.NoNews} = 0 and m.bill = {SortRules.NoMoney}) >= greatest({Regular}, 2 * count(*) filter (where m.signs & {MailSigns.NoNews} <> 0 or m.bill <> {SortRules.NoMoney}))),
        free as (
            select m.* from mail m
            where not m.excluded and not m.starred and m.at < $2 and m.sender <> '' and m.pattern is not null and m.signs is not null and m.bill <> {SortRules.Open}
              and m.sender not in (select address from written)
              and m.sender not in (select sender from answered)),
        item as materialized (
            select m.account_id, m.gmail_id, m.sender, m.pattern, m.at, m.arrived, m.seen, m.from_text, m.row_id, m.inbox_folder, m.other_folder, x.grp, x.judged_by
            from free m
            left join mail_sort x on x.owner_id = $1 and x.account_id = m.account_id and x.sender = m.sender and x.pattern = m.pattern
                -- a header alone makes no newsletter of a sender who seldom sends any: nobody judged it, so the AI is asked
                and (x.judged_by <> '{JudgedBy.Rule}' or x.grp <> '{Groups.Newsletters}' or (m.account_id, m.sender) in (select account_id, sender from news))
            where x.grp is null or (x.grp <> '{Groups.Nothing}'
                and (x.grp <> '{Groups.Bills}' or m.bill = {SortRules.Paid})
                and (x.judged_by <> '{JudgedBy.Rule}' or x.grp <> '{Groups.Newsletters}' or m.unsub)
                -- the words of the mail itself, whoever judged its sort (MailSigns)
                and case x.grp
                    when '{Groups.Newsletters}' then m.signs & {MailSigns.NoNews} = 0 and m.bill = {SortRules.NoMoney}
                    when '{Groups.Offers}' then m.signs & {MailSigns.NoOffer} = 0 and m.bill = {SortRules.NoMoney} and m.at < $2 - interval '{LongDays - Days} days'
                    when '{Groups.Parcels}' then m.signs & {MailSigns.Arrived} <> 0 or (m.signs & {MailSigns.OnTheWay} <> 0 and m.at < $2 - interval '{LongDays - Days} days')
                    when '{Groups.Codes}' then m.signs & {MailSigns.Code} <> 0
                    when '{Groups.Networks}' then m.signs & {MailSigns.NoNetwork} = 0 and (x.judged_by = '{JudgedBy.Rule}' or m.signs & {MailSigns.NoNews} = 0)
                    when '{Groups.Reviews}' then m.signs & {MailSigns.Review} <> 0
                    when '{Groups.Appointments}' then m.signs & {MailSigns.Appointment} <> 0 and m.at < $2 - interval '{LongDays - Days} days'
                    else true end
                -- archiving and filing take mail out of the inbox, so a mail that is not in it is tidy already; only the trash takes it from anywhere
                and (m.inbox_folder is not null or x.grp in (
                      select t.grp from mail_group_target t where t.owner_id = $1 and t.target = '{TargetKind.Trash}'
                      union all
                      select d.grp from (values {TrashByDefault}) as d(grp) where d.grp not in (select grp from mail_group_target where owner_id = $1)))
                and (x.grp, m.sender) not in (select n.grp, n.sender from mail_sort_no n where n.owner_id = $1 and n.sender <> '')
                and (x.grp, m.account_id, m.gmail_id) not in (select n.grp, n.account_id, n.gmail_id from mail_sort_no n where n.owner_id = $1 and n.gmail_id <> '')))

        """);
}
