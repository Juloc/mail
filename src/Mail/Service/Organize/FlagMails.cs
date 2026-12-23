using Base.Core;
using Base.Service;

namespace Mail.Organize;

// F2: read and star (DECISIONS 31: the AI may set them). Routine, with an Undo that puts the old values back.

/// <summary>Marks mails read or unread.</summary>
[Tool(Main = true)]
public sealed class SetRead(IServiceProvider services, TimeProvider clock) : Service<ReadChange, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize), GoesOut = false };

    protected override Error? Validate(ReadChange input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<ReadChange> c)
    {
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        var done = await Organizer.FlagAsync(services, c.Tx, p, "seen", c.In.Read, clock, c.Ct);
        if (done.Ok) c.Changed(c.In.Read ? "read" : "unread", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}

/// <summary>Stars mails or takes the star off.</summary>
[Tool]
public sealed class SetStar(IServiceProvider services, TimeProvider clock) : Service<StarChange, Organized>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoOrganize), GoesOut = false };

    protected override Error? Validate(StarChange input) => input.Check();

    protected override async ValueTask<Result<Organized>> Run(Call<StarChange> c)
    {
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        var done = await Organizer.FlagAsync(services, c.Tx, p, "starred", c.In.Starred, clock, c.Ct);
        if (done.Ok) c.Changed(c.In.Starred ? "star" : "unstar", "mail", done.Value.Id.ToString("D"), null, null);
        return done;
    }
}
