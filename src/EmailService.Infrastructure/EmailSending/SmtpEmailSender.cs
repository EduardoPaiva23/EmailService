using System.Text.RegularExpressions;
using EmailService.Application.Abstractions.EmailSending;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>Envio real via SMTP (MailKit). Nunca lança por falha de envio: devolve o resultado classificado.</summary>
public sealed partial class SmtpEmailSender(
    SmtpConnectionPool pool,
    SmtpOptions options,
    ILogger<SmtpEmailSender> logger) : IEmailSender
{
    private const int ProviderMessageIdMaxLength = 256; // tamanho da coluna Emails.ProviderMessageId

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        MimeMessage mime;
        try
        {
            mime = MimeMessageFactory.Create(message, options);
        }
        catch (InvalidRecipientException ex)
        {
            return new EmailSendResult(EmailSendStatus.PermanentError, Error: ex.Message);
        }

        var progress = new ContentProgress();
        PooledSmtpConnection? connection = null;
        var healthy = false;
        try
        {
            connection = await pool.RentAsync(cancellationToken);

            var request = new SmtpSendRequest(mime) { TransferProgress = progress };
            var result = await connection.Client.SendAsync(FormatOptions.Default, request, cancellationToken);
            connection.MessagesSent++;
            healthy = true;

            var code = result is SmtpSendResult smtp ? (int)smtp.StatusCode : (int?)null;
            var providerId = ExtractProviderMessageId(result.ResponseText, mime.MessageId ?? message.EmailId.ToString("N"));
            logger.LogDebug("Servidor SMTP aceitou {MessageId}: {Response}", mime.MessageId, result.ResponseText);
            return EmailSendResult.Success(providerId) with { SmtpStatusCode = code };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Qualquer erro descarta a conexão (healthy = false): depois de uma
            // falha, o estado da sessão SMTP é incerto. Reabrir é barato perto de
            // arriscar o próximo envio.
            var classified = SmtpErrorClassifier.Classify(ex, progress.ContentFullySent);
            logger.LogWarning(ex, "Envio SMTP falhou ({Status}, conteúdo enviado: {ContentSent}).",
                classified.Status, progress.ContentFullySent);
            return classified;
        }
        finally
        {
            if (connection is not null)
                await pool.ReturnAsync(connection, healthy);
        }
    }

    /// <summary>
    /// Id do provedor: o "queued as X" da resposta ao DATA, quando existe
    /// (Postfix, Mailpit e outros); senão, o Message-Id que nós geramos.
    /// </summary>
    public static string ExtractProviderMessageId(string? responseText, string fallback)
    {
        var match = string.IsNullOrEmpty(responseText) ? null : QueuedAs().Match(responseText);
        var id = match is { Success: true } ? match.Groups[1].Value : fallback;
        return id.Length > ProviderMessageIdMaxLength ? id[..ProviderMessageIdMaxLength] : id;
    }

    [GeneratedRegex(@"queued as\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex QueuedAs();

    /// <summary>
    /// Acompanha os bytes do conteúdo (DATA) já transmitidos. É o que separa
    /// "caiu antes de terminar o envio" (temporário) de "caiu esperando a
    /// resposta" (ambíguo).
    /// </summary>
    private sealed class ContentProgress : ITransferProgress
    {
        private long _transferred;
        private long _total;

        public bool ContentFullySent
        {
            get
            {
                var transferred = Interlocked.Read(ref _transferred);
                var total = Interlocked.Read(ref _total);
                // Sem o total, qualquer byte enviado já é tratado como ambíguo (preferir duplicar a perder).
                return total > 0 ? transferred >= total : transferred > 0;
            }
        }

        public void Report(long bytesTransferred, long totalSize)
        {
            Interlocked.Exchange(ref _total, totalSize);
            Interlocked.Exchange(ref _transferred, bytesTransferred);
        }

        public void Report(long bytesTransferred) => Interlocked.Exchange(ref _transferred, bytesTransferred);
    }
}
