using Base.Core;
using Base.Service;

namespace Mail.Organize;

// F2: the services that move mail. Each writes to the mailbox first and changes the cache only after the server said yes (PLAN section 4); an Undo moves the mails back (UndoOrganize).
// They answer the id of that Undo. Archive, move and restore are routine and name the Undo; trash deletes data and is dangerous (TOOL-03: only a routine tool names an Undo, so trash_mail
// is always asked for, and its answer still carries the id for undo_organize and the toast).

/// <summary>Archives mails: out of the inbox, into All Mail (on a server that is not Gmail into its archive folder). Only for mail of the inbox (from a label folder the same move would take the label off); a mail that search_mail found in All Mail is archived from the inbox too.</summary>
[Tool(Main = true)]
public sealed class ArchiveMail(IServiceProvider services, TimeProvider clock) : Service<MailSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize), GoesOut = false };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MailSelection> c)
    {
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        if (p.Role is not ("inbox" or "all")) return Organizer.NotHere;
        // All Mail is in no copy of Mail's: the mailbox says where it is, or which folder is its archive
        string? target;
        try { target = await p.ServerAsync(c.Ct) is { } server ? await Organizer.ArchiveFolderAsync(server, c.Ct) : null; }
        catch (Data.Mailbox.MailServerException) { return Organizer.ServerFailed; }
        if (target is null) return Organizer.NoArchive;
        var done = await Organizer.MoveAsync(services, c.Tx, p, p.Role == "all" ? Organizer.Inbox : p.Folder, target, "all", clock, c.Ct);
        if (done.Ok) c.Changed("archive", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Moves mails into another folder or label of the same account.</summary>
[Tool]
public sealed class MoveMail(IServiceProvider services, TimeProvider clock) : Service<MoveSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize), GoesOut = false };

    protected override Error? Validate(MoveSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MoveSelection> c)
    {
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        var target = await Organizer.TargetAsync(c.Tx, c.UserId, p, c.In.Target, c.Ct);
        if (!target.Ok) return target.Error!;
        var done = await Organizer.MoveAsync(services, c.Tx, p, p.Folder, target.Value.Folder, target.Value.Role, clock, c.Ct);
        if (done.Ok) c.Changed("move", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Puts mails into the trash. Gmail keeps them there for 30 days and takes their labels off; "undo_organize" brings them back with their labels for one day, "restore_mail" later into the inbox only.</summary>
[Tool(Main = true)]
public sealed class TrashMail(IServiceProvider services, TimeProvider clock) : Service<MailSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize), Preview = typeof(PreviewTrashMail), GoesOut = false, ForeignText = true };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MailSelection> c)
    {
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        if (p.Role == "trash") return Organizer.InTrash;
        string? target;
        try { target = await p.ServerAsync(c.Ct) is { } server ? await Organizer.FolderOfRoleAsync(server, "trash", c.Ct) : null; }
        catch (Data.Mailbox.MailServerException) { return Organizer.ServerFailed; }
        if (target is null) return Organizer.NoTrash;
        var done = await Organizer.MoveAsync(services, c.Tx, p, p.Folder, target, "trash", clock, c.Ct);
        if (done.Ok) c.Changed("trash", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Takes mails out of the trash, back into the inbox. Labels they had before the trash do not come back with it.</summary>
[Tool]
public sealed class RestoreMail(IServiceProvider services, TimeProvider clock) : Service<MailSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize), GoesOut = false };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MailSelection> c)
    {
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        if (p.Role != "trash") return Organizer.NotInTrash;
        var done = await Organizer.MoveAsync(services, c.Tx, p, p.Folder, Organizer.Inbox, "inbox", clock, c.Ct);
        if (done.Ok) c.Changed("restore", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}
