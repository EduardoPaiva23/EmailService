using EmailService.Application.Abstractions.EmailSending;
using MimeKit;
using MimeKit.Text;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>O destinatário não é um endereço único e válido: reenviar não adianta.</summary>
public sealed class InvalidRecipientException(string recipient)
    : Exception($"Destinatário inválido: '{recipient}'.");

/// <summary>Monta a mensagem MIME a partir do e-mail.</summary>
public static class MimeMessageFactory
{
    public static MimeMessage Create(EmailMessage email, SmtpOptions options)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(options.FromName, options.FromAddress));
        message.To.Add(ParseRecipient(email.To));
        message.Subject = email.Subject;

        // Determinístico: um reenvio do mesmo e-mail tem o mesmo Message-Id,
        // o que permite a servidores e clientes reconhecer a duplicata.
        message.MessageId = $"{email.EmailId:N}@{DomainOf(options.FromAddress)}";

        // HTML vai com uma alternativa em texto puro (multipart/alternative):
        // clientes sem HTML a exibem, e filtros de spam desconfiam de e-mail só com HTML.
        var body = new BodyBuilder();
        if (email.IsHtml)
        {
            body.HtmlBody = email.Body;
            body.TextBody = new HtmlToText().Convert(email.Body);
        }
        else
        {
            body.TextBody = email.Body;
        }
        message.Body = body.ToMessageBody();

        return message;
    }

    private static MailboxAddress ParseRecipient(string recipient)
    {
        // Exatamente um endereço com domínio. Evita que "a@x.com, b@y.com" vire dois destinatários.
        if (InternetAddressList.TryParse(recipient, out var list)
            && list.Count == 1
            && list[0] is MailboxAddress mailbox
            && mailbox.Address.Contains('@'))
            return mailbox;

        throw new InvalidRecipientException(recipient);
    }

    private static string DomainOf(string address)
    {
        var at = address.LastIndexOf('@');
        return at >= 0 ? address[(at + 1)..] : "localhost";
    }
}
