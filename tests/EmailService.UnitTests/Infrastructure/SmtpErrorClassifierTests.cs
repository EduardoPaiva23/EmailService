using System.Net.Sockets;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace EmailService.UnitTests.Infrastructure;

public class SmtpErrorClassifierTests
{
    private static SmtpCommandException Command(SmtpStatusCode status, SmtpErrorCode error = SmtpErrorCode.RecipientNotAccepted) =>
        new(error, status, $"{(int)status} resposta do servidor");

    [Theory]
    [InlineData(SmtpStatusCode.ServiceNotAvailable, 421)]
    [InlineData(SmtpStatusCode.MailboxBusy, 450)]
    [InlineData(SmtpStatusCode.ErrorInProcessing, 451)]
    [InlineData(SmtpStatusCode.InsufficientStorage, 452)]
    public void ServerReply4xx_IsTransient(SmtpStatusCode status, int code)
    {
        var result = SmtpErrorClassifier.Classify(Command(status), contentFullySent: false);

        Assert.Equal(EmailSendStatus.TransientError, result.Status);
        Assert.Equal(code, result.SmtpStatusCode);
        Assert.Contains(code.ToString(), result.Error);
    }

    [Theory]
    [InlineData(SmtpStatusCode.MailboxUnavailable, 550)]
    [InlineData(SmtpStatusCode.UserNotLocalTryAlternatePath, 551)]
    [InlineData(SmtpStatusCode.ExceededStorageAllocation, 552)]
    [InlineData(SmtpStatusCode.MailboxNameNotAllowed, 553)]
    [InlineData(SmtpStatusCode.TransactionFailed, 554)]
    public void ServerReply5xx_IsPermanent(SmtpStatusCode status, int code)
    {
        var result = SmtpErrorClassifier.Classify(Command(status), contentFullySent: false);

        Assert.Equal(EmailSendStatus.PermanentError, result.Status);
        Assert.Equal(code, result.SmtpStatusCode);
    }

    [Fact]
    public void ServerReplyAfterContent_IsStillDefinitive()
    {
        // O servidor respondeu ao conteúdo: a resposta é conhecida, não há ambiguidade.
        var result = SmtpErrorClassifier.Classify(
            Command(SmtpStatusCode.TransactionFailed, SmtpErrorCode.MessageNotAccepted), contentFullySent: true);

        Assert.Equal(EmailSendStatus.PermanentError, result.Status);
    }

    [Fact]
    public void AuthenticationFailure_IsTransient_BecauseTheMessageIsNotAtFault()
    {
        var result = SmtpErrorClassifier.Classify(
            new AuthenticationException("535 5.7.8 Authentication credentials invalid"), contentFullySent: false);

        Assert.Equal(EmailSendStatus.TransientError, result.Status);
    }

    public static TheoryData<Exception> ConnectionErrors => new()
    {
        new IOException("conexão encerrada"),
        new SocketException((int)SocketError.ConnectionReset),
        new TimeoutException("tempo esgotado"),
        new SmtpProtocolException("servidor desconectou"),
        new ServiceNotConnectedException("não conectado"),
        new OperationCanceledException("timeout interno")
    };

    [Theory]
    [MemberData(nameof(ConnectionErrors))]
    public void ConnectionError_BeforeContentIsSent_IsTransient(Exception error)
    {
        var result = SmtpErrorClassifier.Classify(error, contentFullySent: false);

        Assert.Equal(EmailSendStatus.TransientError, result.Status);
        Assert.Null(result.SmtpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Theory]
    [MemberData(nameof(ConnectionErrors))]
    public void ConnectionError_AfterContentIsSent_IsAmbiguous(Exception error)
    {
        var result = SmtpErrorClassifier.Classify(error, contentFullySent: true);

        Assert.Equal(EmailSendStatus.Ambiguous, result.Status);
    }

    [Fact]
    public void TlsHandshakeFailure_IsTransient()
    {
        var result = SmtpErrorClassifier.Classify(new SslHandshakeException("certificado inválido"),
            contentFullySent: false);

        Assert.Equal(EmailSendStatus.TransientError, result.Status);
    }
}
