using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using MimeKit;

namespace EmailService.UnitTests.Infrastructure;

public class MimeMessageFactoryTests
{
    private static readonly SmtpOptions Options = new()
    {
        FromAddress = "nao-responda@emailservice.local",
        FromName = "Email Service"
    };

    [Fact]
    public void HtmlEmail_HasHtmlAndPlainTextAlternatives()
    {
        var email = new EmailMessage(Guid.NewGuid(), "cliente@example.com", "Pedido confirmado",
            "<h1>Olá</h1><p>Seu pedido <b>123</b> foi confirmado.</p>", IsHtml: true);

        var mime = MimeMessageFactory.Create(email, Options);

        var alternative = Assert.IsType<MultipartAlternative>(mime.Body);
        Assert.Equal("Pedido confirmado", mime.Subject);
        Assert.Contains("<b>123</b>", mime.HtmlBody);
        Assert.Contains("Seu pedido 123 foi confirmado.", mime.TextBody);
        Assert.DoesNotContain("<", mime.TextBody);
        Assert.Equal(2, alternative.Count);
    }

    [Fact]
    public void PlainTextEmail_HasOnlyTextPart()
    {
        var email = new EmailMessage(Guid.NewGuid(), "cliente@example.com", "Aviso", "Linha 1\nLinha 2", IsHtml: false);

        var mime = MimeMessageFactory.Create(email, Options);

        var text = Assert.IsType<TextPart>(mime.Body);
        Assert.True(text.IsPlain);
        // E-mail usa CRLF como quebra de linha (RFC 5322); o MimeKit normaliza.
        Assert.Equal("Linha 1\r\nLinha 2", mime.TextBody);
        Assert.Null(mime.HtmlBody);
    }

    [Fact]
    public void Addresses_AndDeterministicMessageId()
    {
        var emailId = Guid.NewGuid();
        var email = new EmailMessage(emailId, "cliente@example.com", "Assunto", "Corpo", IsHtml: false);

        var first = MimeMessageFactory.Create(email, Options);
        var second = MimeMessageFactory.Create(email, Options);

        var from = Assert.IsType<MailboxAddress>(Assert.Single(first.From));
        Assert.Equal("nao-responda@emailservice.local", from.Address);
        Assert.Equal("Email Service", from.Name);
        Assert.Equal("cliente@example.com", Assert.IsType<MailboxAddress>(Assert.Single(first.To)).Address);

        // Mesmo e-mail, mesmo Message-Id: um reenvio pode ser reconhecido como duplicata.
        Assert.Equal($"{emailId:N}@emailservice.local", first.MessageId);
        Assert.Equal(first.MessageId, second.MessageId);
    }

    [Theory]
    [InlineData("sem-arroba")]
    [InlineData("a@b.com, c@d.com")]
    public void InvalidOrMultipleRecipients_AreRejected(string recipient)
    {
        var email = new EmailMessage(Guid.NewGuid(), recipient, "Assunto", "Corpo", IsHtml: false);

        Assert.Throws<InvalidRecipientException>(() => MimeMessageFactory.Create(email, Options));
    }
}
