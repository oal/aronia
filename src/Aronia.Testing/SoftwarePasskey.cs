using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Testing;

/// <summary>
/// A software WebAuthn authenticator for tests of passkey sign-in (docs/spec/11-dx-testing.md): it answers the
/// creation options a server sends (<c>navigator.credentials.create</c>) with a new ES256 key pair, a "none"
/// attestation and the authenticator data a platform authenticator would make (user present and verified, a
/// discoverable credential), and request options (<c>navigator.credentials.get</c>) with a signed assertion and an
/// increasing signature counter. Its answers are the JSON a browser's <c>PublicKeyCredential.toJSON()</c> gives, so the
/// server runs the real ceremony on them. One instance holds one credential.
/// </summary>
public sealed class SoftwarePasskey : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private byte[] _userHandle = [];
    private uint _counter;

    /// <summary>The credential's id.</summary>
    public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(16);

    /// <summary>The relying party the credential was created for (from the creation options).</summary>
    public string? RelyingParty { get; private set; }

    /// <summary>Whether a credential was created (<see cref="Create"/>).</summary>
    public bool Registered => RelyingParty is not null;

    /// <summary>Answers creation options (the <c>publicKey</c> object, as JSON) from a page on <paramref name="origin"/>.</summary>
    public string Create(string creationOptionsJson, string origin)
    {
        var options = JsonNode.Parse(creationOptionsJson)!;
        RelyingParty = (string)options["rp"]!["id"]!;
        _userHandle = FromBase64Url((string)options["user"]!["id"]!);
        var clientData = ClientData("webauthn.create", (string)options["challenge"]!, origin);
        var point = _key.ExportParameters(false).Q;
        var coseKey = new Cbor().Map(5).Int(1).Int(2).Int(3).Int(-7).Int(-1).Int(1).Int(-2).Bytes(point.X!).Int(-3).Bytes(point.Y!).ToArray();
        var authenticatorData = new List<byte>(AuthenticatorDataHeader(attested: true));
        authenticatorData.AddRange(new byte[16]); // AAGUID: none
        authenticatorData.Add((byte)(CredentialId.Length >> 8));
        authenticatorData.Add((byte)CredentialId.Length);
        authenticatorData.AddRange(CredentialId);
        authenticatorData.AddRange(coseKey);
        var attestation = new Cbor().Map(3).Text("fmt").Text("none").Text("attStmt").Map(0).Text("authData").Bytes([.. authenticatorData]).ToArray();
        return new JsonObject
        {
            ["id"] = ToBase64Url(CredentialId),
            ["rawId"] = ToBase64Url(CredentialId),
            ["type"] = "public-key",
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = ToBase64Url(clientData),
                ["attestationObject"] = ToBase64Url(attestation),
                ["transports"] = new JsonArray("internal"),
            },
            ["clientExtensionResults"] = new JsonObject(),
            ["authenticatorAttachment"] = "platform",
        }.ToJsonString();
    }

    /// <summary>Answers request options (the <c>publicKey</c> object, as JSON) from a page on <paramref name="origin"/>.</summary>
    public string Get(string requestOptionsJson, string origin)
    {
        if (!Registered)
        {
            throw new InvalidOperationException("This passkey hasn't been created yet.");
        }
        var options = JsonNode.Parse(requestOptionsJson)!;
        if ((string?)options["rpId"] is { } rp && rp != RelyingParty)
        {
            throw new InvalidOperationException($"The passkey is for {RelyingParty}, not {rp}.");
        }
        var clientData = ClientData("webauthn.get", (string)options["challenge"]!, origin);
        _counter++;
        var authenticatorData = AuthenticatorDataHeader(attested: false);
        var signature = _key.SignData([.. authenticatorData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new JsonObject
        {
            ["id"] = ToBase64Url(CredentialId),
            ["rawId"] = ToBase64Url(CredentialId),
            ["type"] = "public-key",
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = ToBase64Url(clientData),
                ["authenticatorData"] = ToBase64Url(authenticatorData),
                ["signature"] = ToBase64Url(signature),
                ["userHandle"] = ToBase64Url(_userHandle),
            },
            ["clientExtensionResults"] = new JsonObject(),
            ["authenticatorAttachment"] = "platform",
        }.ToJsonString();
    }

    private static byte[] ClientData(string type, string challenge, string origin) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["type"] = type, ["challenge"] = challenge, ["origin"] = origin, ["crossOrigin"] = false }.ToJsonString());

    // rpIdHash, flags (user present, user verified, attested credential data on creation), the signature counter.
    private byte[] AuthenticatorDataHeader(bool attested) =>
    [
        .. SHA256.HashData(Encoding.UTF8.GetBytes(RelyingParty!)),
        (byte)(0x01 | 0x04 | (attested ? 0x40 : 0)),
        (byte)(_counter >> 24), (byte)(_counter >> 16), (byte)(_counter >> 8), (byte)_counter,
    ];

    internal static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '='));
    }

    public void Dispose() => _key.Dispose();

    /// <summary>The bit of CBOR (RFC 8949) WebAuthn needs: maps, integers, byte and text strings.</summary>
    private sealed class Cbor
    {
        private readonly List<byte> _bytes = [];

        private void Head(int major, ulong value)
        {
            if (value < 24)
            {
                _bytes.Add((byte)((major << 5) | (int)value));
            }
            else if (value <= byte.MaxValue)
            {
                _bytes.Add((byte)((major << 5) | 24));
                _bytes.Add((byte)value);
            }
            else
            {
                _bytes.Add((byte)((major << 5) | 25));
                _bytes.Add((byte)(value >> 8));
                _bytes.Add((byte)value);
            }
        }

        public Cbor Map(int entries)
        {
            Head(5, (ulong)entries);
            return this;
        }

        public Cbor Int(long value)
        {
            if (value >= 0)
            {
                Head(0, (ulong)value);
            }
            else
            {
                Head(1, (ulong)(-1 - value));
            }
            return this;
        }

        public Cbor Bytes(byte[] value)
        {
            Head(2, (ulong)value.Length);
            _bytes.AddRange(value);
            return this;
        }

        public Cbor Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Head(3, (ulong)bytes.Length);
            _bytes.AddRange(bytes);
            return this;
        }

        public byte[] ToArray() => [.. _bytes];
    }
}
