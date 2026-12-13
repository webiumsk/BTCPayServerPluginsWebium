using BTCPayServer.Plugins.Emails.Services;
using BTCPayServer.Plugins.SatfluxTickets.Services;
using MailKit.Net.Smtp;
using MimeKit;
using Xunit;

namespace BTCPayServer.Plugins.SatfluxTickets.Tests;

public class TicketSmtpClientTests
{
    [Fact]
    public async Task Ticket_email_connects_through_the_host_sender()
    {
        var settings = new EmailSettings { Server = "smtp.example.test", Port = 587, From = "tickets@example.test" };
        var sender = new RecordingHostSender();

        using var client = await EmailService.CreateSmtpClient(sender, settings);

        // The host sender owns the connection, so its SSRF policy decides where it may go.
        Assert.Same(sender.Client, client);
        Assert.Same(settings, sender.ConnectedWith);
    }

    [Fact]
    public async Task Sender_that_cannot_apply_the_host_policy_is_refused()
    {
        var settings = new EmailSettings { Server = "smtp.example.test", Port = 587, From = "tickets@example.test" };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => EmailService.CreateSmtpClient(new ForeignSender(), settings));
    }

    private sealed class RecordingHostSender() : EmailSender(null!, null!, null!)
    {
        public SmtpClient Client { get; } = new();
        public EmailSettings? ConnectedWith { get; private set; }

        public override Task<EmailSettings?> GetEmailSettings() => Task.FromResult<EmailSettings?>(null);

        public override Task<SmtpClient> CreateSmtpClient(EmailSettings settings)
        {
            ConnectedWith = settings;
            return Task.FromResult(Client);
        }
    }

    private sealed class ForeignSender : IEmailSender
    {
        public void SendEmail(MailboxAddress email, string subject, string message) { }
        public void SendEmail(MailboxAddress[] email, MailboxAddress[] cc, MailboxAddress[] bcc, string subject, string message) { }
        public Task<EmailSettings?> GetEmailSettings() => Task.FromResult<EmailSettings?>(null);
    }
}
