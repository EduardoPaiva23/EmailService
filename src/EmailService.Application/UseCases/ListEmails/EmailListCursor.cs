using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace EmailService.Application.UseCases.ListEmails;

/// <summary>
/// Posição na listagem (keyset pagination): o último item da página anterior,
/// identificado por <c>(CreatedAt, Id)</c>. A próxima página começa logo
/// depois dele na ordenação <c>CreatedAt DESC, Id DESC</c>.
/// <para>
/// O Id desempata e-mails criados no mesmo instante; sem ele, itens com o
/// mesmo CreatedAt poderiam ser pulados ou repetidos entre páginas.
/// </para>
/// <para>
/// Para o cliente, o cursor é um texto opaco (Base64Url de 24 bytes): ele só
/// o devolve, sem interpretar. Isso permite mudar o formato no futuro.
/// </para>
/// </summary>
public readonly record struct EmailListCursor(DateTime CreatedAt, Guid Id)
{
    private const int Size = sizeof(long) + 16;

    public string Encode()
    {
        Span<byte> bytes = stackalloc byte[Size];
        BinaryPrimitives.WriteInt64BigEndian(bytes, CreatedAt.Ticks);
        Id.TryWriteBytes(bytes[sizeof(long)..]);
        return Base64UrlEncode(bytes);
    }

    public static bool TryParse(string? text, [NotNullWhen(true)] out EmailListCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        Span<byte> bytes = stackalloc byte[Size];
        if (!TryBase64UrlDecode(text, bytes))
            return false;

        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return false;

        cursor = new EmailListCursor(new DateTime(ticks, DateTimeKind.Utc), new Guid(bytes[sizeof(long)..]));
        return true;
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string text, Span<byte> destination)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        return Convert.TryFromBase64String(base64, destination, out var written) && written == destination.Length;
    }
}
