CREATE TABLE "Access" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Access" PRIMARY KEY AUTOINCREMENT,
    "IsEnabled" INTEGER NOT NULL,
    "Days" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
);

CREATE TABLE "ApiTokens" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_ApiTokens" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "Role" TEXT NOT NULL,
    "TokenHash" BLOB NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "ExpiresUtc" TEXT NULL,
    "LastUsedUtc" TEXT NULL,
    "LastAddress" TEXT NULL
);

CREATE TABLE "AspNetRoleClaims" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_AspNetRoleClaims" PRIMARY KEY AUTOINCREMENT,
    "RoleId" INTEGER NOT NULL,
    "ClaimType" TEXT NULL,
    "ClaimValue" TEXT NULL,
    CONSTRAINT "FK_AspNetRoleClaims_AspNetRoles_RoleId" FOREIGN KEY ("RoleId") REFERENCES "AspNetRoles" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AspNetRoles" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_AspNetRoles" PRIMARY KEY AUTOINCREMENT,
    "Title" TEXT NOT NULL,
    "IsBuiltin" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "Name" TEXT NULL,
    "NormalizedName" TEXT NULL,
    "ConcurrencyStamp" TEXT NULL
);

CREATE TABLE "AspNetUserClaims" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_AspNetUserClaims" PRIMARY KEY AUTOINCREMENT,
    "UserId" INTEGER NOT NULL,
    "ClaimType" TEXT NULL,
    "ClaimValue" TEXT NULL,
    CONSTRAINT "FK_AspNetUserClaims_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AspNetUserLogins" (
    "LoginProvider" TEXT NOT NULL,
    "ProviderKey" TEXT NOT NULL,
    "ProviderDisplayName" TEXT NULL,
    "UserId" INTEGER NOT NULL,
    CONSTRAINT "PK_AspNetUserLogins" PRIMARY KEY ("LoginProvider", "ProviderKey"),
    CONSTRAINT "FK_AspNetUserLogins_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AspNetUserRoles" (
    "UserId" INTEGER NOT NULL,
    "RoleId" INTEGER NOT NULL,
    CONSTRAINT "PK_AspNetUserRoles" PRIMARY KEY ("UserId", "RoleId"),
    CONSTRAINT "FK_AspNetUserRoles_AspNetRoles_RoleId" FOREIGN KEY ("RoleId") REFERENCES "AspNetRoles" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_AspNetUserRoles_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AspNetUserTokens" (
    "UserId" INTEGER NOT NULL,
    "LoginProvider" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "Value" TEXT NULL,
    CONSTRAINT "PK_AspNetUserTokens" PRIMARY KEY ("UserId", "LoginProvider", "Name"),
    CONSTRAINT "FK_AspNetUserTokens_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AspNetUsers" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_AspNetUsers" PRIMARY KEY AUTOINCREMENT,
    "DisplayName" TEXT NOT NULL,
    "Kind" INTEGER NOT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "MustChangePassword" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "DisabledUtc" TEXT NULL,
    "PasswordChangedUtc" TEXT NULL,
    "HostUserName" TEXT NULL,
    "HostUid" INTEGER NULL,
    "HostSeenUtc" TEXT NULL,
    "UserName" TEXT NULL,
    "NormalizedUserName" TEXT NULL,
    "Email" TEXT NULL,
    "NormalizedEmail" TEXT NULL,
    "EmailConfirmed" INTEGER NOT NULL,
    "PasswordHash" TEXT NULL,
    "SecurityStamp" TEXT NULL,
    "ConcurrencyStamp" TEXT NULL,
    "PhoneNumber" TEXT NULL,
    "PhoneNumberConfirmed" INTEGER NOT NULL,
    "TwoFactorEnabled" INTEGER NOT NULL,
    "LockoutEnd" TEXT NULL,
    "LockoutEnabled" INTEGER NOT NULL,
    "AccessFailedCount" INTEGER NOT NULL
, "HostKey" TEXT NULL);

CREATE TABLE "AuditEntries" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_AuditEntries" PRIMARY KEY AUTOINCREMENT,
    "AtUtc" TEXT NOT NULL,
    "UserId" INTEGER NULL,
    "Scheme" TEXT NOT NULL,
    "Action" TEXT NOT NULL,
    "Target" TEXT NULL,
    "Detail" TEXT NULL,
    "Address" TEXT NULL
);

CREATE TABLE BalanceSettings (
    Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
    MaxMembers INTEGER NOT NULL CHECK (MaxMembers > 0)
);

CREATE TABLE "Balancers" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Balancers" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "Position" INTEGER NOT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "Strategy" TEXT NOT NULL,
    "Members" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
, "Dns" TEXT NOT NULL DEFAULT '', "ProxyChoices" TEXT NOT NULL DEFAULT '{}', Weights TEXT NOT NULL DEFAULT '{}');

CREATE TABLE "CertificateBindings" (
    "Transport" TEXT NOT NULL,
    "Address" TEXT NOT NULL,
    "Port" INTEGER NOT NULL,
    "ServerName" TEXT NOT NULL,
    "CertificateId" INTEGER NOT NULL,
    CONSTRAINT "PK_CertificateBindings" PRIMARY KEY ("Transport", "Address", "Port", "ServerName"),
    CONSTRAINT "FK_CertificateBindings_CertificateCatalog_CertificateId" FOREIGN KEY ("CertificateId") REFERENCES "CertificateCatalog" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "CertificateCatalog" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_CertificateCatalog" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "ChainPath" TEXT NOT NULL,
    "KeyPath" TEXT NOT NULL
);

CREATE TABLE "ClientUpdates" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_ClientUpdates" PRIMARY KEY AUTOINCREMENT,
    "IsEnabled" INTEGER NOT NULL,
    "Source" TEXT NOT NULL,
    "Address" TEXT NOT NULL,
    "Token" TEXT NOT NULL,
    "Directory" TEXT NOT NULL,
    "Port" INTEGER NOT NULL,
    "Path" TEXT NOT NULL,
    "IsDefault" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
, "AdditionalSourcesJson" TEXT NOT NULL DEFAULT '[]', "ReleaseSyncJson" TEXT NULL, "LinkedOnly" INTEGER NOT NULL DEFAULT 0);

CREATE TABLE "Clients" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Clients" PRIMARY KEY AUTOINCREMENT,
    "Address" TEXT NOT NULL,
    "ConfigId" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "DailyLimit" INTEGER NOT NULL,
    "Inbound" INTEGER NOT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "Name" TEXT NOT NULL,
    "Note" TEXT NOT NULL,
    "PresharedKey" TEXT NOT NULL,
    "PrivateKey" TEXT NOT NULL,
    "PublicKey" TEXT NOT NULL,
    "SubscriptionId" TEXT NOT NULL,
    "TemplateId" INTEGER NULL,
    "UpdatedUtc" TEXT NOT NULL, "Disconnect" INTEGER NOT NULL DEFAULT 1, "DisconnectRefused" INTEGER NOT NULL DEFAULT 0, "ResolverHanded" INTEGER NOT NULL DEFAULT 0, "Dns" TEXT NOT NULL DEFAULT '', "DnsMode" INTEGER NOT NULL DEFAULT 0, "LimitsJson" TEXT NULL, "OverrideLimits" INTEGER NOT NULL DEFAULT 0, "TrafficResetRx" TEXT NOT NULL DEFAULT '0', "TrafficResetTx" TEXT NOT NULL DEFAULT '0', "TrafficResetUtc" TEXT NULL, "ProxyIds" TEXT NULL, "InboundAccessJson" TEXT NULL, ClientSettingsJson TEXT NULL,
    CONSTRAINT "FK_Clients_Configs_ConfigId" FOREIGN KEY ("ConfigId") REFERENCES "Configs" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ConfigDrafts" (
    "ConfigId" INTEGER NOT NULL CONSTRAINT "PK_ConfigDrafts" PRIMARY KEY,
    "BaseRevision" TEXT NOT NULL,
    "Payload" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "FK_ConfigDrafts_Configs_ConfigId" FOREIGN KEY ("ConfigId") REFERENCES "Configs" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Configs" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Configs" PRIMARY KEY AUTOINCREMENT,
    "Address" TEXT NOT NULL,
    "AllowedIps" TEXT NOT NULL,
    "Blocked" TEXT NOT NULL,
    "ContentPaddingAddition" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "DisableCookies" INTEGER NOT NULL,
    "Dns" TEXT NOT NULL,
    "H1" TEXT NOT NULL,
    "H2" TEXT NOT NULL,
    "H3" TEXT NOT NULL,
    "H4" TEXT NOT NULL,
    "HeaderProtectionKey" TEXT NOT NULL,
    "Host" TEXT NOT NULL,
    "I1" TEXT NULL,
    "I2" TEXT NULL,
    "I3" TEXT NULL,
    "I4" TEXT NULL,
    "I5" TEXT NULL,
    "Inbound" INTEGER NOT NULL,
    "IsDefault" INTEGER NOT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "Jc" INTEGER NOT NULL,
    "Jmax" INTEGER NOT NULL,
    "Jmin" INTEGER NOT NULL,
    "Keepalive" INTEGER NOT NULL,
    "KeepaliveTimeout" TEXT NOT NULL,
    "ListenPort" INTEGER NOT NULL,
    "MaxHandshakeAttempts" TEXT NOT NULL,
    "Mtu" INTEGER NOT NULL,
    "Name" TEXT NOT NULL,
    "Nat" INTEGER NOT NULL,
    "OfflineAfter" INTEGER NOT NULL,
    "Opened" INTEGER NOT NULL,
    "PresharedKey" TEXT NOT NULL,
    "PrivateKey" TEXT NOT NULL,
    "PublicKey" TEXT NOT NULL,
    "RandomTrailers" INTEGER NOT NULL,
    "RejectAfterTime" TEXT NOT NULL,
    "RekeyAfterTime" TEXT NOT NULL,
    "RekeyTimeout" TEXT NOT NULL,
    "S1" INTEGER NOT NULL,
    "S2" INTEGER NOT NULL,
    "S3" INTEGER NOT NULL,
    "S4" INTEGER NOT NULL,
    "ServicesPort" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    "WebSocket" INTEGER NOT NULL,
    "WebSocketPath" TEXT NOT NULL
, "RequireUpdate" INTEGER NOT NULL DEFAULT 0, "UdpPrivate" INTEGER NOT NULL DEFAULT 0, "Ipv6AutoAddress" TEXT NOT NULL DEFAULT '', "CpsProfile" TEXT NULL, "InboundAccessJson" TEXT NULL);

CREATE TABLE "DefaultTemplates" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_DefaultTemplates" PRIMARY KEY AUTOINCREMENT,
    "Payload" TEXT NOT NULL
);

CREATE TABLE DelegatedProfiles (
    Id TEXT NOT NULL PRIMARY KEY,
    DeviceId TEXT NOT NULL UNIQUE,
    ServerId TEXT NOT NULL,
    PeerId TEXT NOT NULL,
    LinkId TEXT NOT NULL,
    OriginId TEXT NOT NULL,
    GrantId TEXT NOT NULL,
    Protocol INTEGER NOT NULL,
    InterfaceId TEXT NOT NULL,
    Generation INTEGER NOT NULL CONSTRAINT CK_DelegatedProfiles_Generation CHECK (Generation > 0),
    PendingAction INTEGER NOT NULL,
    Allowed INTEGER NOT NULL,
    Provisioned INTEGER NOT NULL,
    Retiring INTEGER NOT NULL,
    BindingId TEXT NULL,
    CONSTRAINT CK_DelegatedProfiles_Binding CHECK (Provisioned = 0 OR length(coalesce(BindingId, '')) > 0)
);

CREATE TABLE "FederationIdentity" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_FederationIdentity" PRIMARY KEY,
    "ServerId" TEXT NOT NULL
, "SigningKey" BLOB NULL);

CREATE TABLE "FederationInvitations" (
    "TokenHash" BLOB NOT NULL CONSTRAINT "PK_FederationInvitations" PRIMARY KEY,
    "RoleScopeJson" TEXT NOT NULL,
    "ExpiresUtc" TEXT NOT NULL,
    "AcceptedPeerId" TEXT NULL
);

CREATE TABLE "FederationPeers" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_FederationPeers" PRIMARY KEY,
    "HttpsAddress" TEXT NOT NULL,
    "RolesJson" TEXT NOT NULL,
    "PairedUtc" TEXT NOT NULL
, "LinkId" TEXT NULL, "PeerKey" BLOB NULL, "SendRevision" INTEGER NOT NULL DEFAULT 0, "ReceiveRevision" INTEGER NOT NULL DEFAULT 0, "ReceivedJson" TEXT NULL, "LastAttemptUtc" TEXT NULL, "LastSuccessUtc" TEXT NULL, "ExchangeError" TEXT NULL, "ReplicaReceiveRevision" INTEGER NOT NULL DEFAULT 0, "ReplicaSendRevision" INTEGER NOT NULL DEFAULT 0, "PolicyJson" TEXT NULL, "PolicyRevision" INTEGER NOT NULL DEFAULT 0, "AutomaticRefresh" INTEGER NOT NULL DEFAULT 1, Disabled INTEGER NOT NULL DEFAULT 0, RemoteBlock TEXT NULL, CheckResult TEXT NULL, CheckedUtc TEXT NULL, "ServicesJson" TEXT NULL);

CREATE TABLE "FederationPublicReplicas" (
    "PeerId" TEXT NOT NULL,
    "TokenHash" BLOB NOT NULL,
    "LinkId" TEXT NOT NULL,
    "Body" TEXT NOT NULL,
    "Role" TEXT NOT NULL,
    "ReceivedUtc" TEXT NOT NULL, "TransportProofs" TEXT NULL,
    CONSTRAINT "PK_FederationPublicReplicas" PRIMARY KEY ("PeerId", "TokenHash"),
    CONSTRAINT "FK_FederationPublicReplicas_FederationPeers_PeerId" FOREIGN KEY ("PeerId") REFERENCES "FederationPeers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "FederationRecoveryTickets" (
    "CodeHash" BLOB NOT NULL CONSTRAINT "PK_FederationRecoveryTickets" PRIMARY KEY,
    "Challenge" BLOB NOT NULL,
    "Digest" BLOB NOT NULL,
    "ExpiresUtc" TEXT NOT NULL,
    "LinkId" TEXT NOT NULL,
    "MemberId" INTEGER NULL,
    "PeerId" TEXT NOT NULL,
    "PolicyRevision" INTEGER NOT NULL,
    "Role" TEXT NOT NULL,
    "TokenHash" BLOB NOT NULL,
    CONSTRAINT "FK_FederationRecoveryTickets_FederationPeers_PeerId" FOREIGN KEY ("PeerId") REFERENCES "FederationPeers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "FederationReplicaGrants" (
    "PeerId" TEXT NOT NULL,
    "ClientId" INTEGER NOT NULL,
    "LinkId" TEXT NOT NULL,
    "SourceTokenHash" BLOB NOT NULL,
    "TokenHash" BLOB NOT NULL,
    CONSTRAINT "PK_FederationReplicaGrants" PRIMARY KEY ("PeerId", "ClientId"),
    CONSTRAINT "FK_FederationReplicaGrants_Clients_ClientId" FOREIGN KEY ("ClientId") REFERENCES "Clients" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_FederationReplicaGrants_FederationPeers_PeerId" FOREIGN KEY ("PeerId") REFERENCES "FederationPeers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "FederationReplicaSelections" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_FederationReplicaSelections" PRIMARY KEY,
    "PeerId" TEXT NOT NULL,
    "LinkId" TEXT NOT NULL,
    "Role" TEXT NOT NULL,
    "AnchorClientId" INTEGER NOT NULL,
    "SourceTokenHash" BLOB NOT NULL,
    "TokenHash" BLOB NOT NULL,
    CONSTRAINT "FK_FederationReplicaSelections_Clients_AnchorClientId" FOREIGN KEY ("AnchorClientId") REFERENCES "Clients" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_FederationReplicaSelections_FederationPeers_PeerId" FOREIGN KEY ("PeerId") REFERENCES "FederationPeers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "FederationReplicas" (
    "PeerId" TEXT NOT NULL,
    "TokenHash" BLOB NOT NULL,
    "LinkId" TEXT NOT NULL,
    "Body" TEXT NOT NULL,
    "ReceivedUtc" TEXT NOT NULL, "Role" TEXT NOT NULL DEFAULT 'subscriptions', "Extended" INTEGER NOT NULL DEFAULT 0,
    CONSTRAINT "PK_FederationReplicas" PRIMARY KEY ("PeerId", "TokenHash"),
    CONSTRAINT "FK_FederationReplicas_FederationPeers_PeerId" FOREIGN KEY ("PeerId") REFERENCES "FederationPeers" ("Id") ON DELETE CASCADE
);

CREATE TABLE FederationRevocations (
    PeerId TEXT NOT NULL, LinkId TEXT NOT NULL, PeerKey BLOB NOT NULL,
    PRIMARY KEY (PeerId, LinkId)
);

CREATE TABLE FederationXrayGrants (
    Id TEXT NOT NULL PRIMARY KEY,
    PeerId TEXT NOT NULL REFERENCES FederationPeers(Id) ON DELETE CASCADE,
    LinkId TEXT NOT NULL,
    Role TEXT NOT NULL,
    PublicOnly INTEGER NOT NULL,
    ClientId TEXT NOT NULL REFERENCES XrayClients(Id) ON DELETE CASCADE,
    MemberId TEXT NULL REFERENCES XrayConfigurations(Id) ON DELETE CASCADE,
    SourceTokenHash BLOB NOT NULL,
    TokenHash BLOB NOT NULL
);

CREATE TABLE "GeoSources" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_GeoSources" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "Kind" TEXT NOT NULL,
    "Url" TEXT NOT NULL,
    "Position" INTEGER NOT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NULL,
    "Sha256" TEXT NOT NULL,
    "EntryCount" INTEGER NOT NULL,
    "Size" INTEGER NOT NULL,
    "ETag" TEXT NOT NULL,
    "LastModified" TEXT NOT NULL,
    "LastError" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL
, "DefaultKey" TEXT NOT NULL DEFAULT '');

CREATE TABLE "Outbounds" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Outbounds" PRIMARY KEY AUTOINCREMENT,
    "Address" TEXT NOT NULL,
    "ContentPaddingAddition" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "DisableCookies" INTEGER NOT NULL,
    "Dns" TEXT NOT NULL,
    "H1" TEXT NOT NULL,
    "H2" TEXT NOT NULL,
    "H3" TEXT NOT NULL,
    "H4" TEXT NOT NULL,
    "HeaderProtectionKey" TEXT NOT NULL,
    "Host" TEXT NOT NULL,
    "I1" TEXT NULL,
    "I2" TEXT NULL,
    "I3" TEXT NULL,
    "I4" TEXT NULL,
    "I5" TEXT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "Jc" INTEGER NOT NULL,
    "Jmax" INTEGER NOT NULL,
    "Jmin" INTEGER NOT NULL,
    "Keepalive" INTEGER NOT NULL,
    "KeepaliveTimeout" TEXT NOT NULL,
    "Kind" TEXT NOT NULL,
    "Mark" INTEGER NOT NULL,
    "MaxHandshakeAttempts" TEXT NOT NULL,
    "Mtu" INTEGER NOT NULL,
    "Name" TEXT NOT NULL,
    "PeerKey" TEXT NOT NULL,
    "Port" INTEGER NOT NULL,
    "Position" INTEGER NOT NULL,
    "PresharedKey" TEXT NOT NULL,
    "PrivateKey" TEXT NOT NULL,
    "PublicKey" TEXT NOT NULL,
    "RandomTrailers" INTEGER NOT NULL,
    "RejectAfterTime" TEXT NOT NULL,
    "RekeyAfterTime" TEXT NOT NULL,
    "RekeyTimeout" TEXT NOT NULL,
    "S1" INTEGER NOT NULL,
    "S2" INTEGER NOT NULL,
    "S3" INTEGER NOT NULL,
    "S4" INTEGER NOT NULL,
    "Table" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
, "Proxy" TEXT NOT NULL DEFAULT '', "Probe" TEXT NOT NULL DEFAULT '', "ProbeEvery" INTEGER NOT NULL DEFAULT 0, "ClosePrivate" INTEGER NOT NULL DEFAULT 1, "ParentId" INTEGER NULL, "ProxyId" INTEGER NULL, "ProxyToken" TEXT NOT NULL DEFAULT '', "DiscoveryJson" TEXT NOT NULL DEFAULT '', "CpsProfile" TEXT NULL, XrayPeer TEXT NULL, XrayPeerLink TEXT NOT NULL DEFAULT '', XrayCredential TEXT NOT NULL DEFAULT '');

CREATE TABLE "Panel" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Panel" PRIMARY KEY AUTOINCREMENT,
    "Certificate" TEXT NOT NULL,
    "CertificateKey" TEXT NOT NULL,
    "Domains" TEXT NOT NULL,
    "Language" TEXT NOT NULL,
    "Listen" TEXT NOT NULL,
    "NameTemplate" TEXT NOT NULL,
    "Opened" INTEGER NOT NULL,
    "Path" TEXT NOT NULL,
    "Port" INTEGER NOT NULL,
    "Prereleases" INTEGER NOT NULL,
    "ProxyNameTemplate" TEXT NOT NULL DEFAULT '{PROXY}-{HOST}-{TRANSPORT}',
    "UpdatedUtc" TEXT NOT NULL
, "LocalComponents" INTEGER NOT NULL DEFAULT 0, "SubscriptionNameTemplate" TEXT NOT NULL DEFAULT '{HOST}-{CLIENT}');

CREATE TABLE PersonalAdoptions (
    Confirmation TEXT PRIMARY KEY NOT NULL,
    Request TEXT NOT NULL,
    OwnerId TEXT NOT NULL,
    DeviceId TEXT NOT NULL,
    LegacyName TEXT NOT NULL,
    LegacyUpload INTEGER NOT NULL,
    LegacyDownload INTEGER NOT NULL);

CREATE TABLE "PersonalDevices" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_PersonalDevices" PRIMARY KEY,
    "OwnerId" TEXT NOT NULL,
    "HardwareHash" TEXT NOT NULL,
    "LastSeenUtc" TEXT NULL,
    "Name" TEXT NOT NULL,
    "Allowed" INTEGER NOT NULL,
    "PublishedRevision" INTEGER NOT NULL,
    "AppliedRevision" INTEGER NOT NULL, InstallationHash TEXT NULL, Revoked INTEGER NOT NULL DEFAULT 0, "PublishedHash" TEXT NULL, "PublishedSignature" TEXT NULL, TokenHash TEXT NULL, ProtectedToken TEXT NULL,
    CONSTRAINT "CK_PersonalDevices_Revisions" CHECK (AppliedRevision >= 0 AND AppliedRevision <= PublishedRevision),
    CONSTRAINT "FK_PersonalDevices_PersonalOwners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES "PersonalOwners" ("Id") ON DELETE RESTRICT
);

CREATE TABLE PersonalInterfaceGrants (
    Id TEXT NOT NULL PRIMARY KEY,
    PeerId TEXT NOT NULL REFERENCES FederationPeers(Id) ON DELETE CASCADE,
    LinkId TEXT NOT NULL,
    Protocol INTEGER NOT NULL,
    InterfaceId TEXT NOT NULL
);

CREATE TABLE "PersonalOverrides" (
    "OwnerId" TEXT NOT NULL,
    "ServerId" TEXT NOT NULL,
    "Protocol" INTEGER NOT NULL,
    "InterfaceId" TEXT NOT NULL,
    "Excluded" INTEGER NOT NULL,
    "Priority" INTEGER NULL,
    CONSTRAINT "PK_PersonalOverrides" PRIMARY KEY ("OwnerId", "ServerId", "Protocol", "InterfaceId"),
    CONSTRAINT "CK_PersonalOverrides_Priority" CHECK (Priority IS NULL OR (Priority >= 0 AND Excluded = 0)),
    CONSTRAINT "FK_PersonalOverrides_PersonalOwners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES "PersonalOwners" ("Id") ON DELETE CASCADE
);

CREATE TABLE "PersonalOwners" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_PersonalOwners" PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "TemplateId" INTEGER NULL,
    "Enabled" INTEGER NOT NULL,
    "DeviceLimit" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL, RoutesOnDemand INTEGER NOT NULL DEFAULT 0,
    CONSTRAINT "CK_PersonalOwners_DeviceLimit" CHECK (DeviceLimit >= 0),
    CONSTRAINT "FK_PersonalOwners_Templates_TemplateId" FOREIGN KEY ("TemplateId") REFERENCES "Templates" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "PersonalProfiles" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_PersonalProfiles" PRIMARY KEY,
    "DeviceId" TEXT NOT NULL,
    "ServerId" TEXT NOT NULL,
    "Protocol" INTEGER NOT NULL,
    "InterfaceId" TEXT NOT NULL,
    "Priority" INTEGER NULL,
    "Generation" INTEGER NOT NULL,
    "PendingAction" INTEGER NOT NULL,
    "Allowed" INTEGER NOT NULL,
    "Provisioned" INTEGER NOT NULL,
    "BindingId" TEXT NULL, Retiring INTEGER NOT NULL DEFAULT 0, RemoteGrantId TEXT NULL, WithdrawnThrough INTEGER NULL, Name TEXT NULL, LegacyMember TEXT NULL, ClientSettingsJson TEXT NULL, Adopted INTEGER NOT NULL DEFAULT 0,
    CONSTRAINT "CK_PersonalProfiles_Binding" CHECK (Provisioned = 0 OR length(coalesce(BindingId, '')) > 0),
    CONSTRAINT "CK_PersonalProfiles_Generation" CHECK (Generation > 0),
    CONSTRAINT "CK_PersonalProfiles_Priority" CHECK (Priority >= 0),
    CONSTRAINT "FK_PersonalProfiles_PersonalDevices_DeviceId" FOREIGN KEY ("DeviceId") REFERENCES "PersonalDevices" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "PersonalSubscriptions" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_PersonalSubscriptions" PRIMARY KEY,
    "OwnerId" TEXT NOT NULL,
    "TokenHash" TEXT NOT NULL,
    "ProtectedToken" TEXT NOT NULL,
    "Published" INTEGER NOT NULL,
    CONSTRAINT "FK_PersonalSubscriptions_PersonalOwners_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES "PersonalOwners" ("Id") ON DELETE CASCADE
);

CREATE TABLE "PersonalTemplateTargets" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_PersonalTemplateTargets" PRIMARY KEY,
    "TemplateId" INTEGER NULL,
    "ServerId" TEXT NOT NULL,
    "Protocol" INTEGER NOT NULL,
    "InterfaceId" TEXT NOT NULL,
    "Priority" INTEGER NULL,
    CONSTRAINT "CK_PersonalTemplateTargets_Priority" CHECK (Priority >= 0),
    CONSTRAINT "FK_PersonalTemplateTargets_Templates_TemplateId" FOREIGN KEY ("TemplateId") REFERENCES "Templates" ("Id") ON DELETE CASCADE
);

CREATE TABLE PersonalTrafficRules (
    OwnerId TEXT NOT NULL,
    Scope TEXT NOT NULL,
    SubjectId TEXT NOT NULL,
    Stamp INTEGER NOT NULL,
    Settings TEXT NOT NULL,
    Baseline INTEGER NOT NULL,
    ResetDay INTEGER NOT NULL,
    PRIMARY KEY (OwnerId, Scope, SubjectId));

CREATE TABLE ProfileDays (
    ProfileId TEXT NOT NULL,
    Day INTEGER NOT NULL,
    Upload INTEGER NOT NULL,
    Download INTEGER NOT NULL,
    Revision INTEGER NOT NULL,
    PRIMARY KEY (ProfileId, Day));

CREATE TABLE ProfileRouteVersions (
    Id TEXT NOT NULL PRIMARY KEY,
    Revision TEXT NOT NULL,
    Updated INTEGER NOT NULL);

CREATE TABLE ProfileTraffic (
    Id TEXT NOT NULL,
    OwnerId TEXT NOT NULL,
    DeviceId TEXT NOT NULL,
    ServerId TEXT NOT NULL,
    Protocol TEXT NOT NULL,
    InterfaceId TEXT NOT NULL,
    DeviceName TEXT NOT NULL,
    Name TEXT NOT NULL,
    Source TEXT NOT NULL,
    SeenUpload INTEGER NOT NULL,
    SeenDownload INTEGER NOT NULL,
    Updated INTEGER NOT NULL,
    Applied INTEGER NOT NULL,
    Plan TEXT NOT NULL,
    Error TEXT NOT NULL,
    PRIMARY KEY (Id));

CREATE TABLE "ProxySources" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_ProxySources" PRIMARY KEY AUTOINCREMENT,
    "Source" TEXT NOT NULL
, "IdentityKey" TEXT NOT NULL DEFAULT '', "IdentityVersion" INTEGER NOT NULL DEFAULT 0);

CREATE TABLE "RefreshTokens" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_RefreshTokens" PRIMARY KEY AUTOINCREMENT,
    "SessionId" INTEGER NOT NULL,
    "TokenHash" BLOB NOT NULL,
    "IssuedUtc" TEXT NOT NULL,
    "ExpiresUtc" TEXT NOT NULL,
    "GraceEndUtc" TEXT NULL,
    "UsedUtc" TEXT NULL,
    "ReplacedBy" INTEGER NULL,
    CONSTRAINT "FK_RefreshTokens_Sessions_SessionId" FOREIGN KEY ("SessionId") REFERENCES "Sessions" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Resolver" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Resolver" PRIMARY KEY AUTOINCREMENT,
    "CacheSize" INTEGER NOT NULL,
    "IsEnabled" INTEGER NOT NULL,
    "Listen" TEXT NOT NULL,
    "MaxTtl" INTEGER NOT NULL,
    "MinTtl" INTEGER NOT NULL,
    "NameMinutes" INTEGER NOT NULL,
    "Port" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    "FilesDns" TEXT NOT NULL DEFAULT '', "FilesMode" INTEGER NOT NULL DEFAULT 5);

CREATE TABLE RoutingEntries (
    Id INTEGER NOT NULL CONSTRAINT PK_RoutingEntries PRIMARY KEY AUTOINCREMENT,
    Name TEXT NOT NULL, Position INTEGER NOT NULL, IsEnabled INTEGER NOT NULL, Action TEXT NOT NULL, Outbound TEXT NOT NULL,
    Clients TEXT NOT NULL, Inbounds TEXT NOT NULL, Ports TEXT NOT NULL, SourcePorts TEXT NOT NULL, Protocol TEXT NOT NULL,
    CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL, "ProxyChoice" TEXT NULL);

CREATE TABLE RoutingEntryRules (
    EntryId INTEGER NOT NULL, RuleId INTEGER NOT NULL, Position INTEGER NOT NULL,
    CONSTRAINT PK_RoutingEntryRules PRIMARY KEY (EntryId, RuleId),
    CONSTRAINT FK_RoutingEntryRules_RoutingEntries_EntryId FOREIGN KEY (EntryId) REFERENCES RoutingEntries (Id) ON DELETE CASCADE,
    CONSTRAINT FK_RoutingEntryRules_TrafficRules_RuleId FOREIGN KEY (RuleId) REFERENCES TrafficRules (Id) ON DELETE RESTRICT);

CREATE TABLE "RoutingPresets" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_RoutingPresets" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "Proxy" TEXT NOT NULL,
    "Direct" TEXT NOT NULL,
    "Block" TEXT NOT NULL,
    "AllUdp" INTEGER NOT NULL,
    "Full" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
, "IsDefault" INTEGER NOT NULL DEFAULT 0, "Uid" TEXT NOT NULL DEFAULT '', "ReadOnly" INTEGER NOT NULL DEFAULT 0, "DefaultKey" TEXT NULL);

CREATE TABLE "Seeds" (
    "Name" TEXT NOT NULL CONSTRAINT "PK_Seeds" PRIMARY KEY,
    "Version" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
);

CREATE TABLE "Sessions" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Sessions" PRIMARY KEY AUTOINCREMENT,
    "UserId" INTEGER NOT NULL,
    "Scheme" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "AbsoluteEndUtc" TEXT NOT NULL,
    "EndedUtc" TEXT NULL,
    "Address" TEXT NULL,
    "Agent" TEXT NULL,
    CONSTRAINT "FK_Sessions_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
);

CREATE TABLE "StandIns" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_StandIns" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "Address" TEXT NOT NULL,
    "Real" TEXT NOT NULL,
    "SeenUtc" TEXT NOT NULL
, "Scope" TEXT NOT NULL DEFAULT '', "ExpiresUtc" TEXT NULL);

CREATE TABLE "Standings" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Standings" PRIMARY KEY AUTOINCREMENT,
    "RuleId" INTEGER NOT NULL,
    "Address" TEXT NOT NULL,
    "SeenUtc" TEXT NOT NULL
, "ExpiresUtc" TEXT NULL);

CREATE TABLE "Subscription" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Subscription" PRIMARY KEY AUTOINCREMENT,
    "IsEnabled" INTEGER NOT NULL,
    "Listen" TEXT NOT NULL,
    "Domains" TEXT NOT NULL,
    "Port" INTEGER NOT NULL,
    "Path" TEXT NOT NULL,
    "Certificate" TEXT NOT NULL,
    "CertificateKey" TEXT NOT NULL,
    "UpdateHours" INTEGER NOT NULL,
    "Title" TEXT NOT NULL,
    "UpdatedUtc" TEXT NOT NULL
, "Opened" INTEGER NOT NULL DEFAULT 0, "Separate" INTEGER NOT NULL DEFAULT 0, "LinkedRefreshMinutes" INTEGER NOT NULL DEFAULT 15);

CREATE TABLE "Templates" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Templates" PRIMARY KEY AUTOINCREMENT,
    "AllowedIps" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "Dns" TEXT NOT NULL,
    "Entries" TEXT NOT NULL,
    "Keepalive" INTEGER NULL,
    "Missed" TEXT NOT NULL,
    "Mtu" INTEGER NULL,
    "Name" TEXT NOT NULL,
    "Presets" TEXT NOT NULL,
    "RefreshedUtc" TEXT NULL,
    "UpdatedUtc" TEXT NOT NULL
, "StandIns" INTEGER NOT NULL DEFAULT 0, "DnsMode" INTEGER NOT NULL DEFAULT 0, "PresetsOnly" INTEGER NOT NULL DEFAULT 0, "ProxyIds" TEXT NOT NULL DEFAULT '', "LimitsJson" TEXT NULL, "ProxyFailover" INTEGER NOT NULL DEFAULT 0, "RoutingDnsJson" TEXT NOT NULL DEFAULT '', "DnsSnapshotJson" TEXT NULL, RoutesOnDemand INTEGER NOT NULL DEFAULT 0);

CREATE TABLE "Terms" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Terms" PRIMARY KEY AUTOINCREMENT,
    "Version" INTEGER NOT NULL,
    "UserId" INTEGER NULL,
    "Login" TEXT NOT NULL,
    "AcceptedUtc" TEXT NOT NULL
);

CREATE TABLE "Traffic" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Traffic" PRIMARY KEY AUTOINCREMENT,
    "ClientId" INTEGER NOT NULL,
    "Day" TEXT NOT NULL,
    "Rx" INTEGER NOT NULL,
    "Tx" INTEGER NOT NULL,
    "SeenRx" INTEGER NOT NULL,
    "SeenTx" INTEGER NOT NULL,
    CONSTRAINT "FK_Traffic_Clients_ClientId" FOREIGN KEY ("ClientId") REFERENCES "Clients" ("Id") ON DELETE CASCADE
);

CREATE TABLE TrafficGrants (
    OwnerId TEXT NOT NULL,
    ProfileId TEXT NOT NULL,
    Sequence INTEGER NOT NULL,
    Acknowledged INTEGER NOT NULL,
    Command TEXT NOT NULL,
    Confirmed TEXT NOT NULL,
    Report INTEGER NOT NULL,
    PRIMARY KEY (OwnerId, ProfileId));

CREATE TABLE "TrafficPeriods" (
    "ClientId" INTEGER NOT NULL,
    "Period" TEXT NOT NULL,
    "StartedUtc" TEXT NOT NULL,
    "EndsUtc" TEXT NOT NULL,
    "Rx" INTEGER NOT NULL,
    "Tx" INTEGER NOT NULL,
    "SeenRx" INTEGER NOT NULL,
    "SeenTx" INTEGER NOT NULL,
    "Generation" TEXT NOT NULL,
    "ObservedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_TrafficPeriods" PRIMARY KEY ("ClientId", "Period"),
    CONSTRAINT "FK_TrafficPeriods_Clients_ClientId" FOREIGN KEY ("ClientId") REFERENCES "Clients" ("Id") ON DELETE CASCADE
);

CREATE TABLE TrafficRules (
    Id INTEGER NOT NULL CONSTRAINT PK_TrafficRules PRIMARY KEY AUTOINCREMENT,
    DefaultKey TEXT NULL, Name TEXT NOT NULL, Targets TEXT NOT NULL, DnsMode TEXT NOT NULL DEFAULT 'custom', Dns TEXT NOT NULL, DnsMembers TEXT NOT NULL,
    CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);

CREATE TABLE "TransportProxies" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_TransportProxies" PRIMARY KEY AUTOINCREMENT,
    "AccessVersion" INTEGER NOT NULL DEFAULT 0,
    "AllowAnonymous" INTEGER NOT NULL DEFAULT 0,
    "Certificate" TEXT NOT NULL,
    "CertificateKey" TEXT NOT NULL,
    "Host" TEXT NOT NULL,
    "Hosted" INTEGER NOT NULL DEFAULT 1,
    "HttpMethod" TEXT NOT NULL DEFAULT 'GET',
    "IsEnabled" INTEGER NOT NULL,
    "LegacyConfigId" INTEGER NULL,
    "ListenPort" INTEGER NOT NULL,
    "Name" TEXT COLLATE NOCASE NOT NULL,
    "Opened" INTEGER NOT NULL,
    "OriginHttp" INTEGER NOT NULL,
    "Path" TEXT NOT NULL,
    "Pin" TEXT NOT NULL,
    "Port" INTEGER NOT NULL,
    "ProtocolVersion" INTEGER NOT NULL,
    "Secret" TEXT NOT NULL,
    "ServerName" TEXT NOT NULL,
    "TargetsJson" TEXT NOT NULL DEFAULT '',
    "TokensJson" TEXT NOT NULL DEFAULT '',
    "Transport" TEXT NOT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    "UseCertificate" INTEGER NULL
, "Position" INTEGER NOT NULL DEFAULT 0, "UpstreamCredential" TEXT NOT NULL DEFAULT '');

CREATE TABLE XrayClientPolicies (
    ClientId TEXT NOT NULL PRIMARY KEY REFERENCES XrayClients(Id) ON DELETE CASCADE,
    Position INTEGER NOT NULL,
    Enabled INTEGER NOT NULL,
    ExpiryTime INTEGER NOT NULL,
    TrafficLimit INTEGER NOT NULL,
    IpLimit INTEGER NOT NULL,
    "Group" TEXT NOT NULL,
    LimitHwid INTEGER NULL,
    Upload INTEGER NOT NULL,
    Download INTEGER NOT NULL,
    BlockedUntil INTEGER NOT NULL
);

CREATE TABLE XrayClients (
    Id TEXT NOT NULL PRIMARY KEY,
    PanelId TEXT NOT NULL,
    ProviderEmail TEXT NOT NULL COLLATE NOCASE,
    Name TEXT NOT NULL,
    SubscriptionId TEXT NOT NULL,
    Credential TEXT NOT NULL
, PersonalDeviceId TEXT NULL REFERENCES PersonalDevices(Id) ON DELETE RESTRICT, DelegatedDeviceId TEXT NULL
    REFERENCES DelegatedProfiles(DeviceId) ON DELETE RESTRICT
    CONSTRAINT CK_XrayClients_OneDevice CHECK (PersonalDeviceId IS NULL OR DelegatedDeviceId IS NULL));

CREATE TABLE "XrayConfigurations" (
    Id TEXT NOT NULL PRIMARY KEY,
    InterfaceId TEXT NOT NULL REFERENCES XrayInterfaces (Id) ON DELETE RESTRICT,
    ClientId TEXT NOT NULL REFERENCES XrayClients (Id) ON DELETE RESTRICT,
    Ready INTEGER NOT NULL
, Upload INTEGER NOT NULL DEFAULT 0, Download INTEGER NOT NULL DEFAULT 0, DisplayName TEXT NULL, PreserveProviderEmail INTEGER NOT NULL DEFAULT 0, ClientSettingsJson TEXT NULL);

CREATE TABLE XrayCore (
    Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
    Configuration TEXT NOT NULL
, Revision INTEGER NOT NULL DEFAULT 0, PanelId TEXT NOT NULL DEFAULT '', NextId INTEGER NOT NULL DEFAULT 1, RoutingEnabled INTEGER NOT NULL DEFAULT 1, RoutingTemplate TEXT NOT NULL DEFAULT '');

CREATE TABLE XrayDevices (
    ClientId TEXT NOT NULL REFERENCES XrayClientPolicies(ClientId) ON DELETE CASCADE,
    DeviceHash TEXT NOT NULL,
    Position INTEGER NOT NULL,
    PRIMARY KEY (ClientId, DeviceHash)
);

CREATE TABLE XrayHostGrants (
    ClientId TEXT NOT NULL REFERENCES XrayClientPolicies(ClientId) ON DELETE CASCADE,
    HostId TEXT NOT NULL,
    Position INTEGER NOT NULL,
    InboundId INTEGER NULL,
    PRIMARY KEY (ClientId, HostId)
);

CREATE TABLE XrayInboundSettings (
    InterfaceId TEXT NOT NULL PRIMARY KEY REFERENCES XrayInterfaces(Id) ON DELETE CASCADE,
    Position INTEGER NOT NULL,
    Enabled INTEGER NOT NULL,
    Protocol TEXT NOT NULL,
    Transport TEXT NOT NULL,
    Security TEXT NOT NULL,
    Listen TEXT NOT NULL,
    Port INTEGER NOT NULL,
    Options TEXT NOT NULL,
    HasVariants INTEGER NOT NULL
);

CREATE TABLE "XrayInterfaces" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_XrayInterfaces" PRIMARY KEY,
    "PanelId" TEXT NOT NULL,
    "InboundId" INTEGER NULL,
    "Tag" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "PublishedHost" TEXT NOT NULL,
    "PublishedPort" INTEGER NULL,
    "Managed" INTEGER NOT NULL,
    "CreatedHere" INTEGER NOT NULL,
    "PendingOperation" TEXT NULL,
    "OperationError" TEXT NULL
);

CREATE TABLE XrayVariants (
    Id TEXT NOT NULL PRIMARY KEY,
    InterfaceId TEXT NOT NULL REFERENCES XrayInboundSettings(InterfaceId) ON DELETE CASCADE,
    Position INTEGER NOT NULL,
    Options TEXT NOT NULL
);

CREATE INDEX "EmailIndex" ON "AspNetUsers" ("NormalizedEmail");

CREATE UNIQUE INDEX "IX_ApiTokens_Name" ON "ApiTokens" ("Name");

CREATE INDEX "IX_ApiTokens_Role" ON "ApiTokens" ("Role");

CREATE UNIQUE INDEX "IX_ApiTokens_TokenHash" ON "ApiTokens" ("TokenHash");

CREATE INDEX "IX_AspNetRoleClaims_RoleId" ON "AspNetRoleClaims" ("RoleId");

CREATE INDEX "IX_AspNetUserClaims_UserId" ON "AspNetUserClaims" ("UserId");

CREATE INDEX "IX_AspNetUserLogins_UserId" ON "AspNetUserLogins" ("UserId");

CREATE INDEX "IX_AspNetUserRoles_RoleId" ON "AspNetUserRoles" ("RoleId");

CREATE UNIQUE INDEX "IX_AspNetUsers_HostUserName" ON "AspNetUsers" ("HostUserName");

CREATE INDEX "IX_AuditEntries_AtUtc" ON "AuditEntries" ("AtUtc");

CREATE UNIQUE INDEX "IX_Balancers_Name" ON "Balancers" ("Name");

CREATE INDEX "IX_Balancers_Position" ON "Balancers" ("Position");

CREATE INDEX "IX_CertificateBindings_CertificateId" ON "CertificateBindings" ("CertificateId");

CREATE UNIQUE INDEX "IX_Clients_ConfigId_Name" ON "Clients" ("ConfigId", "Name");

CREATE UNIQUE INDEX "IX_Clients_PublicKey" ON "Clients" ("PublicKey");

CREATE INDEX "IX_Clients_SubscriptionId" ON "Clients" ("SubscriptionId");

CREATE INDEX "IX_Clients_TemplateId" ON "Clients" ("TemplateId");

CREATE UNIQUE INDEX "IX_Configs_Name" ON "Configs" ("Name");

CREATE UNIQUE INDEX IX_DelegatedProfiles_PeerId_LinkId_OriginId
    ON DelegatedProfiles (PeerId, LinkId, OriginId);

CREATE UNIQUE INDEX IX_DelegatedProfiles_Protocol_BindingId ON DelegatedProfiles (Protocol, BindingId);

CREATE INDEX "IX_FederationInvitations_AcceptedPeerId" ON "FederationInvitations" ("AcceptedPeerId");

CREATE INDEX "IX_FederationInvitations_ExpiresUtc" ON "FederationInvitations" ("ExpiresUtc");

CREATE INDEX "IX_FederationPublicReplicas_ReceivedUtc" ON "FederationPublicReplicas" ("ReceivedUtc");

CREATE INDEX "IX_FederationPublicReplicas_TokenHash" ON "FederationPublicReplicas" ("TokenHash");

CREATE INDEX "IX_FederationRecoveryTickets_ExpiresUtc" ON "FederationRecoveryTickets" ("ExpiresUtc");

CREATE INDEX "IX_FederationRecoveryTickets_PeerId" ON "FederationRecoveryTickets" ("PeerId");

CREATE INDEX "IX_FederationReplicaGrants_ClientId" ON "FederationReplicaGrants" ("ClientId");

CREATE UNIQUE INDEX "IX_FederationReplicaGrants_TokenHash" ON "FederationReplicaGrants" ("TokenHash");

CREATE INDEX "IX_FederationReplicaSelections_AnchorClientId" ON "FederationReplicaSelections" ("AnchorClientId");

CREATE UNIQUE INDEX "IX_FederationReplicaSelections_PeerId_Role_AnchorClientId" ON "FederationReplicaSelections" ("PeerId", "Role", "AnchorClientId");

CREATE UNIQUE INDEX "IX_FederationReplicaSelections_TokenHash" ON "FederationReplicaSelections" ("TokenHash");

CREATE INDEX "IX_FederationReplicas_ReceivedUtc" ON "FederationReplicas" ("ReceivedUtc");

CREATE INDEX "IX_FederationReplicas_TokenHash" ON "FederationReplicas" ("TokenHash");

CREATE INDEX IX_FederationXrayGrants_ClientId ON FederationXrayGrants(ClientId);

CREATE INDEX IX_FederationXrayGrants_MemberId ON FederationXrayGrants(MemberId);

CREATE INDEX IX_FederationXrayGrants_PeerId_LinkId_Role_PublicOnly
    ON FederationXrayGrants(PeerId, LinkId, Role, PublicOnly);

CREATE UNIQUE INDEX IX_FederationXrayGrants_TokenHash ON FederationXrayGrants(TokenHash);

CREATE UNIQUE INDEX "IX_GeoSources_Name" ON "GeoSources" ("Name");

CREATE INDEX "IX_GeoSources_Position" ON "GeoSources" ("Position");

CREATE UNIQUE INDEX "IX_Outbounds_Mark" ON "Outbounds" ("Mark");

CREATE UNIQUE INDEX "IX_Outbounds_Name" ON "Outbounds" ("Name");

CREATE INDEX "IX_Outbounds_ParentId" ON "Outbounds" ("ParentId");

CREATE INDEX "IX_Outbounds_Position" ON "Outbounds" ("Position");

CREATE INDEX IX_PersonalAdoptions_OwnerId ON PersonalAdoptions (OwnerId);

CREATE UNIQUE INDEX "IX_PersonalDevices_OwnerId_HardwareHash" ON "PersonalDevices" ("OwnerId", "HardwareHash");

CREATE UNIQUE INDEX IX_PersonalDevices_OwnerId_InstallationHash
    ON PersonalDevices (OwnerId, InstallationHash);

CREATE UNIQUE INDEX IX_PersonalDevices_TokenHash ON PersonalDevices (TokenHash);

CREATE UNIQUE INDEX IX_PersonalInterfaceGrants_PeerId_Protocol_InterfaceId
    ON PersonalInterfaceGrants (PeerId, Protocol, InterfaceId);

CREATE INDEX "IX_PersonalOwners_TemplateId" ON "PersonalOwners" ("TemplateId");

CREATE UNIQUE INDEX "IX_PersonalProfiles_DeviceId_ServerId_Protocol_InterfaceId" ON "PersonalProfiles" ("DeviceId", "ServerId", "Protocol", "InterfaceId");

CREATE UNIQUE INDEX "IX_PersonalProfiles_ServerId_Protocol_BindingId" ON "PersonalProfiles" ("ServerId", "Protocol", "BindingId");

CREATE UNIQUE INDEX "IX_PersonalSubscriptions_OwnerId" ON "PersonalSubscriptions" ("OwnerId");

CREATE UNIQUE INDEX "IX_PersonalSubscriptions_TokenHash" ON "PersonalSubscriptions" ("TokenHash");

CREATE UNIQUE INDEX "IX_PersonalTemplateTargets_ServerId_Protocol_InterfaceId" ON "PersonalTemplateTargets" ("ServerId", "Protocol", "InterfaceId") WHERE TemplateId IS NULL;

CREATE UNIQUE INDEX "IX_PersonalTemplateTargets_TemplateId_ServerId_Protocol_InterfaceId" ON "PersonalTemplateTargets" ("TemplateId", "ServerId", "Protocol", "InterfaceId");

CREATE INDEX IX_ProfileTraffic_OwnerId ON ProfileTraffic (OwnerId);

CREATE INDEX "IX_RefreshTokens_SessionId" ON "RefreshTokens" ("SessionId");

CREATE UNIQUE INDEX "IX_RefreshTokens_TokenHash" ON "RefreshTokens" ("TokenHash");

CREATE INDEX IX_RoutingEntries_Position ON RoutingEntries (Position);

CREATE UNIQUE INDEX IX_RoutingEntryRules_EntryId_Position ON RoutingEntryRules (EntryId, Position);

CREATE INDEX IX_RoutingEntryRules_RuleId ON RoutingEntryRules (RuleId);

CREATE UNIQUE INDEX "IX_RoutingPresets_DefaultKey" ON "RoutingPresets" ("DefaultKey");

CREATE UNIQUE INDEX "IX_RoutingPresets_Name" ON "RoutingPresets" ("Name");

CREATE UNIQUE INDEX "IX_RoutingPresets_Uid" ON "RoutingPresets" ("Uid");

CREATE INDEX "IX_Sessions_UserId_EndedUtc" ON "Sessions" ("UserId", "EndedUtc");

CREATE UNIQUE INDEX "IX_StandIns_Name_Scope" ON "StandIns" ("Name", "Scope");

CREATE UNIQUE INDEX "IX_Standings_RuleId_Address" ON "Standings" ("RuleId", "Address");

CREATE UNIQUE INDEX "IX_Templates_Name" ON "Templates" ("Name");

CREATE UNIQUE INDEX IX_TrafficRules_DefaultKey ON TrafficRules (DefaultKey);

CREATE UNIQUE INDEX IX_TrafficRules_Name ON TrafficRules (Name);

CREATE UNIQUE INDEX "IX_Traffic_ClientId_Day" ON "Traffic" ("ClientId", "Day");

CREATE UNIQUE INDEX "IX_TransportProxies_LegacyConfigId" ON "TransportProxies" ("LegacyConfigId");

CREATE UNIQUE INDEX "IX_TransportProxies_Name_Transport" ON "TransportProxies" ("Name", "Transport");

CREATE INDEX IX_XrayClients_DelegatedDeviceId ON XrayClients (DelegatedDeviceId);

CREATE UNIQUE INDEX IX_XrayClients_PanelId_DelegatedDeviceId ON XrayClients (PanelId, DelegatedDeviceId);

CREATE UNIQUE INDEX IX_XrayClients_PanelId_PersonalDeviceId ON XrayClients (PanelId, PersonalDeviceId);

CREATE UNIQUE INDEX IX_XrayClients_PanelId_ProviderEmail ON XrayClients(PanelId, ProviderEmail);

CREATE INDEX IX_XrayClients_PersonalDeviceId ON XrayClients (PersonalDeviceId);

CREATE INDEX IX_XrayClients_SubscriptionId ON XrayClients(SubscriptionId);

CREATE UNIQUE INDEX IX_XrayConfigurations_ClientId_InterfaceId ON XrayConfigurations(ClientId, InterfaceId);

CREATE INDEX IX_XrayConfigurations_InterfaceId ON XrayConfigurations(InterfaceId);

CREATE UNIQUE INDEX "IX_XrayInterfaces_PanelId_InboundId" ON "XrayInterfaces" ("PanelId", "InboundId");

CREATE UNIQUE INDEX "IX_XrayInterfaces_PanelId_Tag" ON "XrayInterfaces" ("PanelId", "Tag");

CREATE INDEX IX_XrayVariants_InterfaceId ON XrayVariants(InterfaceId);

CREATE UNIQUE INDEX "RoleNameIndex" ON "AspNetRoles" ("NormalizedName");

CREATE UNIQUE INDEX "UserNameIndex" ON "AspNetUsers" ("NormalizedUserName");

CREATE TRIGGER FederationReplicaGrantRevokeOnRenewal
AFTER UPDATE OF SubscriptionId ON Clients
WHEN OLD.SubscriptionId <> NEW.SubscriptionId
BEGIN
    DELETE FROM FederationReplicaGrants WHERE ClientId = NEW.Id;
END;

CREATE TRIGGER FederationReplicaSelectionOnClientDelete
BEFORE DELETE ON Clients
BEGIN
    UPDATE FederationReplicaSelections
    SET AnchorClientId = (SELECT MIN(Id) FROM Clients WHERE SubscriptionId = OLD.SubscriptionId AND Id <> OLD.Id)
    WHERE AnchorClientId = OLD.Id AND Role IN ('subscriptions', 'subscriptions-public')
        AND EXISTS (SELECT 1 FROM Clients WHERE SubscriptionId = OLD.SubscriptionId AND Id <> OLD.Id);
END;

CREATE TRIGGER FederationReplicaSelectionOnClientUpdate
AFTER UPDATE OF SubscriptionId ON Clients
WHEN OLD.SubscriptionId <> NEW.SubscriptionId
BEGIN
    UPDATE FederationReplicaSelections
    SET AnchorClientId = (SELECT MIN(Id) FROM Clients WHERE SubscriptionId = OLD.SubscriptionId AND Id <> OLD.Id)
    WHERE AnchorClientId = OLD.Id AND Role IN ('subscriptions', 'subscriptions-public')
        AND EXISTS (SELECT 1 FROM Clients WHERE SubscriptionId = OLD.SubscriptionId AND Id <> OLD.Id);
    DELETE FROM FederationReplicaSelections WHERE AnchorClientId = OLD.Id;
END;

INSERT INTO "TrafficRules" VALUES (1, 'route-fallback', 'Default DNS', '', 'default', '', '{}', '2026-11-25 00:00:00+00:00', '2026-11-25 00:00:00+00:00');

INSERT INTO "RoutingEntries" VALUES (1, 'Default DNS', 2147483647, 1, 'direct', '', '', '', '', '', 'any', '2026-11-25 00:00:00+00:00', '2026-11-25 00:00:00+00:00', NULL);

INSERT INTO "RoutingEntryRules" VALUES (1, 1, 0);
