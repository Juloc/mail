using Base.Core;
using Base.Service;

namespace Mail.Compose;

/// <summary>What the compose page starts with (<see cref="Drafting"/>): nothing, a reply, a reply to all, a forward or an opened draft of a mail of the person.</summary>
[NoTool("the AI writes through proposals")]
public sealed class ComposeModel(IServiceProvider services) : Service<ComposeRequest, ComposeDraft>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    protected override Error? Validate(ComposeRequest input)
    {
        var v = new Validator();
        v.OneOf("mode", input.Mode, [ComposeRequest.New, ComposeRequest.Reply, ComposeRequest.ReplyAll, ComposeRequest.Forward, ComposeRequest.Draft]);
        if (input.Mode != ComposeRequest.New && string.IsNullOrEmpty(input.FolderId) && string.IsNullOrEmpty(input.MailId)) v.Fail("folder", Validator.Required);
        return v.Error;
    }

    protected override async ValueTask<Result<ComposeDraft>> Run(Call<ComposeRequest> c) => await Drafting.ReadAsync(services, c.UserId, c.In, c.Ct);
}
