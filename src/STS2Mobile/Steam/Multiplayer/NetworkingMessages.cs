using ProtoBuf;

namespace STS2Mobile.Steam.Multiplayer;

// The few fields we need from steamnetworkingsockets_messages*.proto.

[ProtoContract]
internal class NetCertificate
{
    [ProtoMember(1)]
    public int KeyType { get; set; }

    [ProtoMember(2)]
    public byte[] KeyData { get; set; }
}

[ProtoContract]
internal class NetCertificateRequest
{
    [ProtoMember(1)]
    public NetCertificate Cert { get; set; }
}

[ProtoContract]
internal class NetCertificateSigned
{
    [ProtoMember(4)]
    public byte[] Cert { get; set; }

    [ProtoMember(5, DataFormat = DataFormat.FixedSize)]
    public ulong CaKeyId { get; set; }

    [ProtoMember(6)]
    public byte[] CaSignature { get; set; }
}

[ProtoContract]
internal class RendezvousHeader
{
    [ProtoMember(8)]
    public string FromIdentity { get; set; }
}
