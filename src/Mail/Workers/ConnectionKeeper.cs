using Mail.Data.Mailbox;
using Microsoft.Extensions.Hosting;

namespace Mail.Workers;

/// <summary>At the start of the app every connected account gets its ready connection (<see cref="MailSessions.Keep"/>); the sessions look after it from then on. The start waits for nothing.</summary>
public sealed class ConnectionKeeper(MailSessions sessions) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.Keep();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
