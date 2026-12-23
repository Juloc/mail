using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Sync;

namespace Mail.Tidy;

/// <summary>The two buttons of the tidy page for the ticked proposals ("Verschieben", "Verwerfen"); the rules are <see cref="TidyApply"/>. The page's own service: the AI uses <see cref="ApplyTidy"/>, one proposal at a time.</summary>
[NoTool("the tidy page's own service for many ticked rows; the AI's tool is apply_tidy")]
public sealed class ApplyTidyPicks(DataSources data, SyncRound round, IMailServerFactory factory, TimeProvider clock) : Service<TidyPick, TidyDone>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(TidyPick input) => input.Check();

    protected override async ValueTask<Result<TidyDone>> Run(Call<TidyPick> c)
    {
        var done = await TidyApply.RunAsync(c.Tx, data.Write, round, factory, clock.GetUtcNow(), c.UserId, c.In.Act, c.In.Ids, c.Ct);
        if (done.Ok && c.In.Act == TidyPick.Move) c.Changed("move", "tidy", "", null, null);
        return done;
    }
}

/// <summary>What the AI sends for one proposal of <c>read_tidy</c>: its id and what to do with it.</summary>
/// <param name="Id">The id of the proposal, as read_tidy gives it.</param>
/// <param name="Act">"move" moves the mail into the label the AI chose earlier (the default); "dismiss" drops the proposal and moves nothing.</param>
public sealed record TidyDecision(Guid Id, string Act = TidyPick.Move)
{
    public Error? Check()
    {
        var v = new Validator();
        if (Id == Guid.Empty) v.Fail("id", Validator.Required);
        v.OneOf("act", Act, [TidyPick.Move, TidyPick.Dismiss]);
        return v.Error;
    }
}

/// <summary>
/// Accepts or drops one open tidy proposal of the person (its mail goes into the label, or the proposal is dropped). Same rules as the buttons of the tidy page (<see cref="TidyApply"/>): the level of the mailbox is read again, the mail must still be in the inbox.
/// Routine: the target is always an existing label, and <c>undo_tidy</c> takes the step back (a moved mail returns to the inbox, a dropped proposal is open again).
/// </summary>
[Tool]
public sealed class ApplyTidy(DataSources data, SyncRound round, IMailServerFactory factory, TimeProvider clock) : Service<TidyDecision, TidyDone>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoTidy), GoesOut = false };

    protected override Error? Validate(TidyDecision input) => input.Check();

    protected override async ValueTask<Result<TidyDone>> Run(Call<TidyDecision> c)
    {
        var done = await TidyApply.RunAsync(c.Tx, data.Write, round, factory, clock.GetUtcNow(), c.UserId, c.In.Act, [c.In.Id], c.Ct);
        if (!done.Ok) return done;
        // a dismissal of something that is not open (or not there, or not theirs) changes nothing: said as an error, never "ok" (so the undo can never flip a row the call left alone)
        if (done.Value is { Changed: 0, Gone: 0, Already: 0 }) return Error.NotFound("tidy.not_found", "This proposal is not open (anymore).");
        c.Changed(c.In.Act, "tidy", c.In.Id.ToString("D"), null, null);
        return done;
    }
}
