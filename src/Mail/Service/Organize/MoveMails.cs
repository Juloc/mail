using Base.Core;
using Base.Service;

namespace Mail.Organize;

// F2: the services that move mail. Each writes to the mailbox first and changes the cache only after the server said yes (PLAN section 4); an Undo moves the mails back (UndoOrganize).
// They answer the id of that Undo. Archive, move and restore are routine and name the Undo; trash deletes data and is dangerous (TOOL-03: only a routine tool names an Undo, so trash_mail
// is always asked for, and its answer still carries the id for undo_organize and the toast).

/// <summary>Archives mails: out of the inbox, into All Mail. Only from the inbox: from a label folder the same move would take the label off.</summary>
[Tool(Main = true)]
public sealed class ArchiveMail(IServiceProvider services, TimeProvider clock) : Service<MailSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize) };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MailSelection> c)
    {
        var p = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!p.Ok) return p.Error!;
        if (p.Value.Role != "inbox") return Organizer.NotHere;
        var target = await Organizer.FolderOfRoleAsync(c.Tx, c.UserId, p.Value.Account.Id, "all", c.Ct);
        if (target is null) return Mail.Tools.MailAccess.NoSuchFolder;
        var done = await Organizer.MoveAsync(services, c.Tx, c.UserId, p.Value, target, clock, c.Ct);
        if (done.Ok) c.Changed("archive", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Moves mails into another folder or label of the same account.</summary>
[Tool]
public sealed class MoveMail(IServiceProvider services, TimeProvider clock) : Service<MoveSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize) };

    protected override Error? Validate(MoveSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MoveSelection> c)
    {
        var p = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!p.Ok) return p.Error!;
        var target = await Organizer.TargetAsync(c.Tx, c.UserId, p.Value, c.In.Target, c.Ct);
        if (!target.Ok) return target.Error!;
        var done = await Organizer.MoveAsync(services, c.Tx, c.UserId, p.Value, target.Value, clock, c.Ct);
        if (done.Ok) c.Changed("move", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Puts mails into the trash. Gmail keeps them there for 30 days; "restore_mail" or "undo_organize" brings them back.</summary>
[Tool(Main = true)]
public sealed class TrashMail(IServiceProvider services, TimeProvider clock) : Service<MailSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewTrashMail) };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MailSelection> c)
    {
        var p = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!p.Ok) return p.Error!;
        if (p.Value.Role == "trash") return Organizer.InTrash;
        var target = await Organizer.FolderOfRoleAsync(c.Tx, c.UserId, p.Value.Account.Id, "trash", c.Ct);
        if (target is null) return Mail.Tools.MailAccess.NoSuchFolder;
        var done = await Organizer.MoveAsync(services, c.Tx, c.UserId, p.Value, target, clock, c.Ct);
        if (done.Ok) c.Changed("trash", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Takes mails out of the trash, back into the inbox.</summary>
[Tool]
public sealed class RestoreMail(IServiceProvider services, TimeProvider clock) : Service<MailSelection, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize) };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<MailSelection> c)
    {
        var p = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!p.Ok) return p.Error!;
        if (p.Value.Role != "trash") return Organizer.NotInTrash;
        var target = await Organizer.FolderOfRoleAsync(c.Tx, c.UserId, p.Value.Account.Id, "inbox", c.Ct);
        if (target is null) return Mail.Tools.MailAccess.NoSuchFolder;
        var done = await Organizer.MoveAsync(services, c.Tx, c.UserId, p.Value, target, clock, c.Ct);
        if (done.Ok) c.Changed("restore", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}
