using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record ProfileAccessDraft(string Stamp, bool? BindDevice, bool? AmneziaGeoOnly);

internal sealed record ProfileAccessState(
    string Stamp,
    bool? BindDevice,
    bool? AmneziaGeoOnly,
    bool TemplateBindDevice,
    bool TemplateAmneziaGeoOnly,
    bool Bound,
    bool Pending,
    bool Remote);

internal sealed class ProfileAccessChanges
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Next => Volatile.Read(ref _next).Task;

    internal void Published()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _next, next).TrySetResult();
    }
}

internal static class ProfileAccessPanel
{
    internal static void MapProfileAccess(this RouteGroupBuilder group)
    {
        const string path = "/profile-access/{kind}/{id}";
        var limit = new RequestSizeLimitAttribute(2048);
        group.MapGet(path, ReadAsync);
        group.MapPut(path, SaveAsync).WithMetadata(limit).NotifyPeers("amnezia", "subscriptions");
        group.MapPost(path + "/unbind", UnbindAsync).WithMetadata(limit).NotifyPeers("amnezia", "subscriptions");
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context,
        ProfileAdmission admission,
        ProfileAccessChanges changes,
        string kind,
        string id,
        string? after,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var notice = changes.Next;
        var state = await admission.SettingsAsync(kind, id, ct).ConfigureAwait(false);
        if (after == state.Stamp && !state.Remote && kind != "template")
        {
            using var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var duration = TimeSpan.FromSeconds(25);
            var timeout = Task.Delay(duration, expiry.Token);
            await Task.WhenAny(notice, timeout).ConfigureAwait(false);
            await expiry.CancelAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            state = await admission.SettingsAsync(kind, id, ct).ConfigureAwait(false);
        }

        return Results.Ok(state);
    }

    private static async Task<IResult> SaveAsync(
        ProfileAdmission admission,
        string kind,
        string id,
        ProfileAccessDraft draft,
        CancellationToken ct)
    {
        var state = await admission.SaveAsync(kind, id, draft, false, ct).ConfigureAwait(false);
        return Results.Ok(state);
    }

    private static async Task<IResult> UnbindAsync(
        ProfileAdmission admission,
        string kind,
        string id,
        ProfileAccessDraft draft,
        CancellationToken ct)
    {
        var state = await admission.SaveAsync(kind, id, draft, true, ct).ConfigureAwait(false);
        return Results.Ok(state);
    }
}

internal sealed partial class ProfileAdmission
{
    internal async Task<ProfileAccessState> SettingsAsync(
        string kind,
        string id,
        CancellationToken ct)
    {
        var policy = await EditableAsync(kind, id, ct).ConfigureAwait(false);
        return State(policy);
    }

    private async Task<Policy> EditableAsync(
        string kind,
        string id,
        CancellationToken ct)
    {
        var policy = await PolicyAsync(kind, id, ct).ConfigureAwait(false) ?? throw PanelFault.Missing();
        if (kind != "personal" && policy.Target.PersonalId is not null)
        {
            throw PanelFault.Missing();
        }

        if (kind == "xray" && policy.Target.XrayId is { } binding)
        {
            var independent = PersonalXrayBindings.IndependentConfigurations(_db);
            if (!await independent.AnyAsync(row => row.Id == binding && row.Ready && _db.XrayInterfaces.Any(item =>
                item.Id == row.InterfaceId && item.Managed && item.PanelId == row.Client.PanelId), ct).ConfigureAwait(false))
            {
                throw PanelFault.Missing();
            }
        }

        if (kind == "awg" && policy.Target.ClientId is { } peer)
        {
            var independent = PersonalAwgBindings.Independent(_db);
            if (!await independent.AnyAsync(row => row.Id == peer, ct).ConfigureAwait(false))
            {
                throw PanelFault.Missing();
            }
        }

        return policy;
    }

    private static ProfileAccessState State(Policy policy)
    {
        var own = policy.Rule;
        var template = policy.Template;
        var stamp = PanelRevision.Of(new { policy.Target, Own = own?.Revision, Template = template?.Revision });
        var bind = policy.Target.IsTemplate ? policy.Bind : own?.BindDevice;
        var only = policy.Target.IsTemplate ? policy.Only : own?.AmneziaGeoOnly;
        return new ProfileAccessState(stamp, bind, only, template?.BindDevice == true,
            template?.AmneziaGeoOnly == true, policy.Bound, own?.Pending == true, policy.Target.Remote);
    }

    internal async Task<ProfileAccessState> SaveAsync(
        string kind,
        string id,
        ProfileAccessDraft draft,
        bool unbind,
        CancellationToken ct)
    {
        var rule = await _db.AloneAsync(ChangeAsync, ct).ConfigureAwait(false);
        if (rule is not null && !await ApplyAsync(kind, id, rule).ConfigureAwait(false))
        {
            throw PanelFault.ApplyFailed();
        }

        return await SettingsAsync(kind, id, ct).ConfigureAwait(false);

        async Task<ProfileAdmissionEntity?> ChangeAsync()
        {
            var policy = await EditableAsync(kind, id, ct).ConfigureAwait(false);
            var state = State(policy);
            if (state.Stamp != draft.Stamp)
            {
                throw PanelFault.Changed();
            }

            var target = policy.Target;
            if (target.Remote)
            {
                throw PanelFault.RemoteAdmission();
            }

            var current = policy.Rule ?? target.NewRule();
            if (unbind)
            {
                if (!policy.Bound || target.IsTemplate)
                {
                    throw PanelFault.Changed();
                }

                Clear(current, true);
            }
            else
            {
                if (target.IsTemplate && (draft.BindDevice is null || draft.AmneziaGeoOnly is null))
                {
                    throw PanelFault.Invalid();
                }

                if (draft.BindDevice == state.BindDevice && draft.AmneziaGeoOnly == state.AmneziaGeoOnly)
                {
                    return current.Pending ? current : null;
                }

                if (target.IsTemplate && (draft.BindDevice == true || draft.AmneziaGeoOnly == true))
                {
                    await RequireLocalAsync(target.TemplateId, ct).ConfigureAwait(false);
                }

                var was = policy.Flags;
                current.BindDevice = draft.BindDevice;
                current.AmneziaGeoOnly = draft.AmneziaGeoOnly;
                var next = policy with { Rule = current };
                if (target.IsTemplate)
                {
                    await ProfileAdmissionRules.RefreshTemplateAsync(_db, target.TemplateId, next.Bind, next.Only, ct)
                        .ConfigureAwait(false);
                }
                else if (was != next.Flags)
                {
                    var forget = !next.Bind;
                    Clear(current, forget);
                }
            }

            await StoreAsync(current, ct).ConfigureAwait(false);
            return current;
        }
    }

    private static void Clear(ProfileAdmissionEntity rule, bool forget)
    {
        rule.ProtectedSecret = null;
        rule.ActiveFlags = 0;
        if (forget)
        {
            rule.DeviceHash = null;
            rule.XrayDeviceHash = null;
        }
    }

    private async Task RequireLocalAsync(long? templateId, CancellationToken ct)
    {
        var local = ProfileAdmissionEntity.LocalServers(_db);
        var targets = _db.PersonalTemplateTargets.Where(row => row.TemplateId == templateId);
        var overrides = from entry in _db.PersonalOverrides
                        join owner in _db.PersonalOwners on entry.OwnerId equals owner.Id
                        where owner.TemplateId == templateId && !entry.Excluded
                        select entry.ServerId;
        if (await targets.AnyAsync(row => !local.Contains(row.ServerId), ct).ConfigureAwait(false)
            || await overrides.AnyAsync(id => !local.Contains(id), ct).ConfigureAwait(false))
        {
            throw PanelFault.RemoteAdmission();
        }

        var owners = _db.PersonalOwners.Where(owner => owner.TemplateId == templateId);
        await AdmissionTarget.RequireRemoteReleaseAsync(_db, owners, ct).ConfigureAwait(false);
    }
}
