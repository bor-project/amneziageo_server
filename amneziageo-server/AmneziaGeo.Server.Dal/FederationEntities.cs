namespace AmneziaGeo.Server.Dal;

internal sealed class FederationIdentityEntity
{
    public int Id { get; set; }

    public Guid ServerId { get; set; }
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
}
