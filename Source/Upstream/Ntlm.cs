using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Connections.Features;

namespace Upstream;

/// <summary>
/// Server side of NTLMv2 for one test account, per connection as in IIS
/// </summary>
public static class Ntlm
{
    public const string UserName = "portway";
    public const string Domain = "DEV";
    public const string Password = "Portway-Dev-1";

    // MD4 of the UTF-16LE password, .NET has no public MD4
    private static readonly byte[] PasswordHash = Convert.FromHexString("9d4fca8fed81ebde9108b99dfb6b8b6b");
    private static readonly byte[] Signature = "NTLMSSP\0"u8.ToArray();
    private const uint Flags = 0xE2898215;

    private sealed class Session
    {
        public byte[]? Challenge { get; set; }
        public bool Authenticated { get; set; }
    }

    /// <summary>
    /// Returns true on an authenticated connection, otherwise writes the next 401 of the handshake
    /// </summary>
    public static bool Authenticate(HttpContext context)
    {
        var items = context.Features.Get<IConnectionItemsFeature>()!.Items;
        if (!items.TryGetValue(typeof(Session), out var stored))
            items[typeof(Session)] = stored = new Session();
        var session = (Session)stored!;
        if (session.Authenticated && context.Request.Headers.Authorization.Count == 0)
            return true;

        var message = ReadMessage(context.Request.Headers.Authorization);
        var type = message is { Length: >= 12 } && message.AsSpan().StartsWith(Signature)
            ? BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(8))
            : 0;

        var reply = "NTLM";
        session.Authenticated = false;
        if (type == 1)
        {
            session.Challenge = RandomNumberGenerator.GetBytes(8);
            reply = "NTLM " + Convert.ToBase64String(ChallengeMessage(session.Challenge));
        }
        else if (type == 3 && session.Challenge is { } challenge)
        {
            session.Challenge = null;
            session.Authenticated = IsValid(message!, challenge);
            if (session.Authenticated)
                return true;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = reply;
        return false;
    }

    private static byte[]? ReadMessage(string? header)
    {
        if (header is null || !header.StartsWith("NTLM ", StringComparison.OrdinalIgnoreCase))
            return null;
        var buffer = new byte[header.Length];
        return Convert.TryFromBase64String(header[5..], buffer, out var length) ? buffer[..length] : null;
    }

    private static byte[] ChallengeMessage(byte[] challenge)
    {
        var target = Encoding.Unicode.GetBytes(Domain);
        var info = new MemoryStream();
        WriteAttribute(info, 2, target);
        WriteAttribute(info, 1, Encoding.Unicode.GetBytes("UPSTREAM"));
        WriteAttribute(info, 7, BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()));
        WriteAttribute(info, 0, []);

        const int header = 56;
        var message = new byte[header + target.Length + info.Length];
        Signature.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 2);
        WriteField(message, 12, target.Length, header);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(20), Flags);
        challenge.CopyTo(message, 24);
        WriteField(message, 40, (int)info.Length, header + target.Length);
        new byte[] { 10, 0, 0, 0, 0, 0, 0, 15 }.CopyTo(message, 48);
        target.CopyTo(message, header);
        info.ToArray().CopyTo(message, header + target.Length);
        return message;
    }

    private static void WriteAttribute(MemoryStream stream, ushort id, byte[] value)
    {
        stream.Write(BitConverter.GetBytes(id));
        stream.Write(BitConverter.GetBytes((ushort)value.Length));
        stream.Write(value);
    }

    private static void WriteField(byte[] message, int at, int length, int offset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at + 2), (ushort)length);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(at + 4), (uint)offset);
    }

    private static bool IsValid(byte[] message, byte[] challenge)
    {
        var response = ReadField(message, 20);
        var domain = Encoding.Unicode.GetString(ReadField(message, 28));
        var user = Encoding.Unicode.GetString(ReadField(message, 36));
        if (response.Length <= 16 || !user.Equals(UserName, StringComparison.OrdinalIgnoreCase) || !domain.Equals(Domain, StringComparison.OrdinalIgnoreCase))
            return false;

        var key = HMACMD5.HashData(PasswordHash, Encoding.Unicode.GetBytes(user.ToUpperInvariant() + domain));
        var expected = HMACMD5.HashData(key, (byte[])[.. challenge, .. response[16..]]);
        return CryptographicOperations.FixedTimeEquals(expected, response[..16]);
    }

    private static ReadOnlySpan<byte> ReadField(byte[] message, int at)
    {
        if (message.Length < at + 8)
            return [];
        var length = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(at));
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(at + 4));
        return offset + length <= message.Length ? message.AsSpan((int)offset, length) : [];
    }
}
