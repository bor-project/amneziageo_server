namespace AmneziaGeo.Server.Dal;

internal sealed class FederationIdentityEntity
{
    public int Id { get; set; }

    public Guid ServerId { get; set; }

    public byte[]? SigningKey { get; set; }
}

internal sealed class FederationInvitationEntity
{
    public byte[] TokenHash { get; set; } = [];

    public required string RoleScopeJson { get; set; }

    public DateTime ExpiresUtc { get; set; }

    public Guid? AcceptedPeerId { get; set; }
}

internal sealed class FederationPeerEntity
{
    public Guid Id { get; set; }

    public required string HttpsAddress { get; set; }

    public required string RolesJson { get; set; }

    public DateTime PairedUtc { get; set; }

    public string? LinkId { get; set; }

    public byte[]? PeerKey { get; set; }

    public long SendRevision { get; set; }

    public long ReceiveRevision { get; set; }

    public string? ReceivedJson { get; set; }

    public DateTime? LastAttemptUtc { get; set; }

    public DateTime? LastSuccessUtc { get; set; }

    public string? ExchangeError { get; set; }
}
