using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// D-154 employee lifecycle over the real HTTP pipeline on its own host
/// (own tenant + seeded store.max_employees_per_branch=2 entitlement, so
/// the shared fixture tenant is untouched): owner creates a Branch
/// Manager, activation link → login, BM creates a cashier in own branch
/// only, seat limit blocks the third, deactivate releases the seat,
/// BM updates/removes-from-branch, contacts hidden at branch level.
/// </summary>
public sealed class EmployeeHttpTests
{
    [Fact]
    public async Task Employee_lifecycle_levels_limit_and_activation()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        var otherBranchId = await SeedBranchAsync(host, tenantId, storeId, "Second", "second", isMain: false);
        await SeedEntitlementAsync(host, tenantId, limit: 2);

        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var branchManagerRole = RoleId(roles, "Branch Manager");
        var cashierRole = RoleId(roles, "Cashier");

        // Owner creates the Branch Manager (pending + activation link).
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", ownerToken, new
            {
                displayName = "Bilal Manager", email = "bm@example.com",
                mobile = "03001110001", branchId, roleId = branchManagerRole
            });
        Assert.Equal(HttpStatusCode.Created, status);
        using var created = JsonDocument.Parse(body);
        Assert.Equal("pending", created.RootElement.GetProperty("employee")
            .GetProperty("status").GetString());
        Assert.False(created.RootElement.GetProperty("reusedExistingAccount").GetBoolean());
        var bmToken = created.RootElement.GetProperty("activationToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(bmToken));

        // Pending employee cannot log in before activation.
        var (preStatus, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/login", null,
            new { email = "bm@example.com", password = "BmPass12345!" });
        Assert.NotEqual(HttpStatusCode.OK, preStatus);

        await ActivateAsync(host, bmToken!, "BmPass12345!");
        var bmAccess = await LoginAsync(host, "bm@example.com", "BmPass12345!");

        // BM creates a cashier in own branch (seat 2 of 2).
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", bmAccess, new
            {
                displayName = "Cashier One", email = "cashier1@example.com",
                mobile = "03001110002", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Created, status);
        using var cashierDoc = JsonDocument.Parse(body);
        var cashierId = cashierDoc.RootElement.GetProperty("employee")
            .GetProperty("userId").GetGuid();
        var cashierToken = cashierDoc.RootElement.GetProperty("activationToken").GetString();
        await ActivateAsync(host, cashierToken!, "CashierPass123!");
        _ = await LoginAsync(host, "cashier1@example.com", "CashierPass123!");

        // Usage: 2 of 2.
        var usage = await GetJsonAsync(host, $"/access/branches/{branchId}/employee-usage", ownerToken);
        Assert.Equal(2, usage.RootElement.GetProperty("used").GetInt32());
        Assert.Equal(2, usage.RootElement.GetProperty("limit").GetInt32());
        Assert.True(usage.RootElement.GetProperty("isConfigured").GetBoolean());
        Assert.Equal(0, usage.RootElement.GetProperty("remaining").GetInt32());

        // Third employee blocked by the seat limit.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", bmAccess, new
            {
                displayName = "Third Person", email = "third@example.com",
                mobile = "03001110003", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("access.employee_limit_reached", body, StringComparison.Ordinal);

        // BM cannot create in another branch.
        var otherRoles = await GetJsonAsync(host, $"/access/branches/{otherBranchId}/roles", ownerToken);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", bmAccess, new
            {
                displayName = "Other Branch", email = "other@example.com",
                mobile = "03001110004", branchId = otherBranchId,
                roleId = RoleId(otherRoles, "Cashier")
            });
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // BM list (branch filter): contacts withheld.
        var bmList = await GetJsonAsync(host,
            $"/tenants/{tenantId}/employees?branchId={branchId}", bmAccess);
        Assert.Equal(2, bmList.RootElement.GetArrayLength());
        Assert.All(bmList.RootElement.EnumerateArray(), e =>
            Assert.Equal(JsonValueKind.Null, e.GetProperty("email").ValueKind));

        // Owner deactivates the cashier: seat released, status suspended.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{cashierId}/deactivate", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var deactivated = JsonDocument.Parse(body);
        Assert.Equal("suspended", deactivated.RootElement.GetProperty("status").GetString());
        usage = await GetJsonAsync(host, $"/access/branches/{branchId}/employee-usage", ownerToken);
        Assert.Equal(1, usage.RootElement.GetProperty("used").GetInt32());

        // BM creates a replacement, updates their name, removes from branch.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", bmAccess, new
            {
                displayName = "Cashier Two", email = "cashier2@example.com",
                mobile = "03001110005", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Created, status);
        using var replacement = JsonDocument.Parse(body);
        var replacementId = replacement.RootElement.GetProperty("employee")
            .GetProperty("userId").GetGuid();

        (status, body) = await SendAsync(host, HttpMethod.Patch,
            $"/tenants/{tenantId}/employees/{replacementId}", bmAccess,
            new { displayName = "Cashier Two Updated", mobile = (string?)null });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Cashier Two Updated", body, StringComparison.Ordinal);

        (status, body) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{replacementId}/branches/{branchId}", bmAccess);
        Assert.Equal(HttpStatusCode.OK, status);
        using var removed = JsonDocument.Parse(body);
        Assert.Equal(0, removed.RootElement.GetProperty("branches").GetArrayLength());

        // Owner list: contacts visible, suspended cashier present.
        var ownerList = await GetJsonAsync(host, $"/tenants/{tenantId}/employees", ownerToken);
        Assert.Contains(ownerList.RootElement.EnumerateArray(), e =>
            e.GetProperty("status").GetString() == "suspended"
            && e.GetProperty("email").GetString() == "cashier1@example.com");
    }

    /// <summary>Review M1/M2/M7: a Branch Manager cannot reissue or
    /// create-reuse a peer Branch Manager's activation link, cannot
    /// grant/strip assignment-managing roles via the branch-role PUT,
    /// cannot strip the owner, and cannot reissue a multi-branch
    /// employee. Legit sole-branch reissue still works; token
    /// responses carry Cache-Control: no-store.</summary>
    [Fact]
    public async Task Branch_manager_peer_owner_and_put_guards()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        var otherBranchId = await SeedBranchAsync(host, tenantId, storeId, "Second", "second", isMain: false);
        await SeedEntitlementAsync(host, tenantId, limit: 20);
        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var branchManagerRole = RoleId(roles, "Branch Manager");
        var cashierRole = RoleId(roles, "Cashier");
        var otherRoles = await GetJsonAsync(host, $"/access/branches/{otherBranchId}/roles", ownerToken);
        var otherCashierRole = RoleId(otherRoles, "Cashier");

        // BM1 created + activated; create response is no-store.
        var (bm1Id, bm1Token, cacheControl) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, branchManagerRole,
            "Branch Mgr One", "bm1@example.com", "03002220001");
        Assert.Contains("no-store", cacheControl ?? string.Empty, StringComparison.Ordinal);
        await ActivateAsync(host, bm1Token!, "BmOnePass123!");
        var bm1 = await LoginAsync(host, "bm1@example.com", "BmOnePass123!");

        // Peer BM2 pending: BM1 reissue and create-reuse both denied.
        var (bm2Id, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, branchManagerRole,
            "Branch Mgr Two", "bm2@example.com", "03002220002");
        // M6 residual: BM1's list flags BM2 as a branch peer (never
        // tenant peer), and never flags BM1 themself.
        var bm1List = await GetJsonAsync(host,
            $"/tenants/{tenantId}/employees?branchId={branchId}", bm1);
        Assert.Equal((false, true), PeerFlags(bm1List, bm2Id));
        Assert.Equal((false, false), PeerFlags(bm1List, bm1Id));
        var (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{bm2Id}/activation-link", bm1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", bm1, new
            {
                displayName = "Branch Mgr Two", email = "bm2@example.com",
                mobile = "03002220002", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // Owner reissue works and is no-store; BM2 activates.
        var (reStatus, reBody, reCache) = await SendWithHeadersAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{bm2Id}/activation-link", ownerToken);
        Assert.Equal(HttpStatusCode.OK, reStatus);
        Assert.Contains("no-store", reCache ?? string.Empty, StringComparison.Ordinal);
        using var reDoc = JsonDocument.Parse(reBody);
        await ActivateAsync(host,
            reDoc.RootElement.GetProperty("activationToken").GetString()!, "BmTwoPass123!");

        // PUT guards: BM1 cannot grant Branch Manager, strip peer BM2,
        // or strip the owner; keeping a cashier's role is fine.
        var (cashierId, cashierToken, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Cashier Guard", "cashier-guard@example.com", "03002220003");
        (status, _) = await SendAsync(host, HttpMethod.Put,
            $"/access/branches/{branchId}/users/{cashierId}/roles", bm1,
            new { roleIds = new[] { branchManagerRole } });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Put,
            $"/access/branches/{branchId}/users/{bm2Id}/roles", bm1,
            new { roleIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Put,
            $"/access/branches/{branchId}/users/{cashierId}/roles", bm1,
            new { roleIds = new[] { cashierRole } });
        Assert.Equal(HttpStatusCode.OK, status);

        var ownerList = await GetJsonAsync(host, $"/tenants/{tenantId}/employees", ownerToken);
        // Owner actor: peer flags are always false (owner may manage
        // everyone); a cashier is nobody's peer.
        Assert.Equal((false, false), PeerFlags(ownerList, bm2Id));
        Assert.Equal((false, false), PeerFlags(ownerList, cashierId));
        var ownerId = ownerList.RootElement.EnumerateArray()
            .Single(e => e.GetProperty("isOwner").GetBoolean())
            .GetProperty("userId").GetGuid();
        (status, _) = await SendAsync(host, HttpMethod.Put,
            $"/access/branches/{branchId}/users/{ownerId}/roles", ownerToken,
            new { roleIds = new[] { cashierRole } });
        Assert.Equal(HttpStatusCode.OK, status);
        (status, _) = await SendAsync(host, HttpMethod.Put,
            $"/access/branches/{branchId}/users/{ownerId}/roles", bm1,
            new { roleIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{ownerId}/branches/{branchId}", bm1);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // Legit sole-branch reissue by BM1 still works.
        (status, var body) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{cashierId}/activation-link", bm1);
        Assert.Equal(HttpStatusCode.OK, status);
        using var cashierLink = JsonDocument.Parse(body);
        await ActivateAsync(host,
            cashierLink.RootElement.GetProperty("activationToken").GetString()!,
            "CashierGuard123!");

        // Multi-branch pending employee: BM1 (one branch only) cannot
        // reissue — sole-branch rule.
        var (multiId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Multi Branch", "multi@example.com", "03002220004");
        (status, _) = await SendAsync(host, HttpMethod.Put,
            $"/access/branches/{otherBranchId}/users/{multiId}/roles", ownerToken,
            new { roleIds = new[] { otherCashierRole } });
        Assert.Equal(HttpStatusCode.OK, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{multiId}/activation-link", bm1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        _ = bm1Id;
        _ = cashierToken;
    }

    /// <summary>Review M1/M3/M5/M7: a Business Manager cannot
    /// reissue/create-reuse/deactivate/remove a peer Business Manager
    /// or a pending owner, cannot reactivate a suspended owner, and
    /// activation links die on removal (both endpoints) and
    /// suspension.</summary>
    [Fact]
    public async Task Business_manager_peer_owner_and_activation_binding_guards()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        await SeedEntitlementAsync(host, tenantId, limit: 20);
        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var cashierRole = RoleId(roles, "Cashier");
        var tenantRoles = await GetJsonAsync(host, "/access/roles", ownerToken);
        var managerRole = RoleId(tenantRoles, "Manager");

        async Task AssignManagerAsync(Guid userId)
        {
            var (s, b) = await SendAsync(host, HttpMethod.Put,
                $"/access/users/{userId}/roles", ownerToken,
                new { roleIds = new[] { managerRole } });
            Assert.True(s == HttpStatusCode.OK, $"assign Manager: {(int)s} {b}");
        }

        var (mgr1Id, mgr1Token, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Biz Mgr One", "mgr1@example.com", "03003330001");
        await ActivateAsync(host, mgr1Token!, "MgrOnePass123!");
        await AssignManagerAsync(mgr1Id);
        var mgr1 = await LoginAsync(host, "mgr1@example.com", "MgrOnePass123!");

        // Peer Business Manager, still pending.
        var (mgr2Id, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Biz Mgr Two", "mgr2@example.com", "03003330002");
        await AssignManagerAsync(mgr2Id);
        // M6 residual: Mgr1's list flags Mgr2 as a tenant peer (their
        // branch job is Cashier, so not a branch peer), never self;
        // the owner's list flags nobody.
        var mgr1List = await GetJsonAsync(host, $"/tenants/{tenantId}/employees", mgr1);
        Assert.Equal((true, false), PeerFlags(mgr1List, mgr2Id));
        Assert.Equal((false, false), PeerFlags(mgr1List, mgr1Id));
        var mgrOwnerList = await GetJsonAsync(host, $"/tenants/{tenantId}/employees", ownerToken);
        Assert.Equal((false, false), PeerFlags(mgrOwnerList, mgr2Id));
        var (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{mgr2Id}/activation-link", mgr1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", mgr1, new
            {
                displayName = "Biz Mgr Two", email = "mgr2@example.com",
                mobile = "03003330002", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{mgr2Id}/deactivate", mgr1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{mgr2Id}", mgr1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        // Same peer guard on the pre-existing members endpoint.
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/members/{mgr2Id}", mgr1);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // Pending owner: Manager reissue/create-reuse denied, owner
        // reissue works.
        var (pendOwnerId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Pending Owner", "pendowner@example.com", "03003330003");
        (status, var setOwnerBody) = await SendAsync(host, HttpMethod.Put,
            $"/tenants/{tenantId}/members/{pendOwnerId}/owner", ownerToken,
            new { isOwner = true });
        Assert.True(status == HttpStatusCode.OK,
            $"set-owner: {(int)status} {setOwnerBody}");
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendOwnerId}/activation-link", mgr1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees", mgr1, new
            {
                displayName = "Pending Owner", email = "pendowner@example.com",
                mobile = "03003330003", branchId, roleId = cashierRole
            });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, var ownerLinkBody) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendOwnerId}/activation-link", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var ownerLink = JsonDocument.Parse(ownerLinkBody);
        await ActivateAsync(host,
            ownerLink.RootElement.GetProperty("activationToken").GetString()!,
            "PendOwner123!");

        // Suspended owner: Manager cannot reactivate, owner can.
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendOwnerId}/deactivate", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendOwnerId}/reactivate", mgr1);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendOwnerId}/reactivate", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);

        // M5: link issued, then removed via employee endpoint —
        // redemption fails. Same via the tenant members endpoint.
        var (goneId, goneToken, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Gone Person", "gone@example.com", "03003330004");
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{goneId}", ownerToken);
        Assert.Equal(HttpStatusCode.NoContent, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null,
            new { token = goneToken, newPassword = "GonePass12345!" });
        Assert.NotEqual(HttpStatusCode.NoContent, status);

        var (gone2Id, gone2Token, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Gone Two", "gone2@example.com", "03003330005");
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/members/{gone2Id}", ownerToken);
        Assert.True(status is HttpStatusCode.NoContent or HttpStatusCode.OK,
            $"members remove: {(int)status}");
        (status, _) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null,
            new { token = gone2Token, newPassword = "GonePass12345!" });
        Assert.NotEqual(HttpStatusCode.NoContent, status);

        // M5: suspended pending employee's link cannot be redeemed;
        // after reactivate + reissue it can.
        var (suspId, suspToken, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Susp Person", "susp@example.com", "03003330006");
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspId}/deactivate", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null,
            new { token = suspToken, newPassword = "SuspPass12345!" });
        Assert.NotEqual(HttpStatusCode.NoContent, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspId}/reactivate", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        (status, var suspLinkBody) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspId}/activation-link", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using var suspLink = JsonDocument.Parse(suspLinkBody);
        await ActivateAsync(host,
            suspLink.RootElement.GetProperty("activationToken").GetString()!,
            "SuspPass12345!");
    }

    /// <summary>Audit F-01: tenant level is one rule on every
    /// lifecycle endpoint — fresh tenants.members.manage AND
    /// access.assignments.manage, as on create. A custom role holding
    /// only one of the pair cannot reactivate, remove, reissue an
    /// activation link (the pending-Branch-Manager takeover) or
    /// remove-from-branch at tenant level; the pair holder can;
    /// Branch Manager own-branch paths are unchanged.</summary>
    [Fact]
    public async Task Single_permission_tenant_role_cannot_run_employee_lifecycle()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        await SeedEntitlementAsync(host, tenantId, limit: 20);
        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var branchManagerRole = RoleId(roles, "Branch Manager");
        var cashierRole = RoleId(roles, "Cashier");

        async Task<Guid> CreateCustomRoleAsync(string name, params string[] permissions)
        {
            var (s, b) = await SendAsync(host, HttpMethod.Post, "/access/roles", ownerToken,
                new { name, description = (string?)null, permissions });
            Assert.True(s == HttpStatusCode.Created, $"create role {name}: {(int)s} {b}");
            using var doc = JsonDocument.Parse(b);
            return doc.RootElement.GetProperty("id").GetGuid();
        }

        var membersOnlyRole = await CreateCustomRoleAsync(
            "Members Only", "tenants.members.manage");
        var assignmentsOnlyRole = await CreateCustomRoleAsync(
            "Assignments Only", "access.assignments.manage");
        var pairRole = await CreateCustomRoleAsync(
            "Lifecycle Pair", "tenants.members.manage", "access.assignments.manage");

        async Task<string> MakeActorAsync(
            string name, string email, string mobile, string password,
            Guid branchRoleId, Guid? tenantRoleId)
        {
            var (userId, token, _) = await CreateEmployeeAsync(
                host, ownerToken, tenantId, branchId, branchRoleId, name, email, mobile);
            await ActivateAsync(host, token!, password);
            if (tenantRoleId is { } roleId)
            {
                var (s, b) = await SendAsync(host, HttpMethod.Put,
                    $"/access/users/{userId}/roles", ownerToken,
                    new { roleIds = new[] { roleId } });
                Assert.True(s == HttpStatusCode.OK, $"assign role {email}: {(int)s} {b}");
            }
            return await LoginAsync(host, email, password);
        }

        var membersOnly = await MakeActorAsync("Members Only Actor",
            "members-only@example.com", "03004440001", "MembersOnly123!",
            cashierRole, membersOnlyRole);
        var assignmentsOnly = await MakeActorAsync("Assignments Only Actor",
            "assignments-only@example.com", "03004440002", "AssignmentsOnly123!",
            cashierRole, assignmentsOnlyRole);
        var pair = await MakeActorAsync("Lifecycle Pair Actor",
            "lifecycle-pair@example.com", "03004440003", "LifecyclePair123!",
            cashierRole, pairRole);
        var bm = await MakeActorAsync("Branch Mgr Lifecycle",
            "bm-lifecycle@example.com", "03004440004", "BmLifecycle123!",
            branchManagerRole, null);

        // Reissue: neither single-permission actor may reissue the
        // pending Branch Manager's activation link; the pair may.
        var (pendingBmId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, branchManagerRole,
            "Pending Branch Mgr", "pending-bm@example.com", "03004440005");
        var (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendingBmId}/activation-link", membersOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendingBmId}/activation-link", assignmentsOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{pendingBmId}/activation-link", pair);
        Assert.Equal(HttpStatusCode.OK, status);

        // Reactivate: single-permission actors refused, pair allowed.
        var (suspendedId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Suspended Cashier", "suspended-cashier@example.com", "03004440006");
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspendedId}/deactivate", ownerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspendedId}/reactivate", membersOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspendedId}/reactivate", assignmentsOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspendedId}/reactivate", bm);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{suspendedId}/reactivate", pair);
        Assert.Equal(HttpStatusCode.OK, status);

        // Remove: single-permission actors (and a Branch Manager)
        // refused, pair allowed.
        var (removableId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Removable Cashier", "removable-cashier@example.com", "03004440007");
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{removableId}", membersOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{removableId}", assignmentsOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{removableId}", bm);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{removableId}", pair);
        Assert.Equal(HttpStatusCode.NoContent, status);

        // Members-delete bypass (audit F-01 residual): the pre-existing
        // DELETE /tenants/{id}/members/{userId} required only
        // tenants.members.manage, so the members-only actor could
        // remove through it what the employee endpoint just refused.
        // It now requires the same fresh pair; the pair holder removes.
        var (memberTargetId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Member Target", "member-target@example.com", "03004440010");
        (status, var memberDeniedBody) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/members/{memberTargetId}", membersOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("access.denied", memberDeniedBody, StringComparison.Ordinal);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/members/{memberTargetId}", assignmentsOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/members/{memberTargetId}", bm);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        // The target survived every refused attempt.
        var stillThere = await GetJsonAsync(host, $"/tenants/{tenantId}/employees", ownerToken);
        Assert.Contains(stillThere.RootElement.EnumerateArray(),
            e => e.GetProperty("userId").GetGuid() == memberTargetId);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/members/{memberTargetId}", pair);
        Assert.True(status is HttpStatusCode.NoContent or HttpStatusCode.OK,
            $"pair members remove: {(int)status}");

        // Remove-from-branch: tenant level is the pair, not
        // assignments.manage alone; the Branch Manager's own-branch
        // path still works.
        var (branchTargetId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Branch Target", "branch-target@example.com", "03004440008");
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{branchTargetId}/branches/{branchId}",
            assignmentsOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{branchTargetId}/branches/{branchId}",
            membersOnly);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{branchTargetId}/branches/{branchId}", pair);
        Assert.Equal(HttpStatusCode.OK, status);

        var (bmTargetId, _, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Bm Branch Target", "bm-branch-target@example.com", "03004440009");
        (status, _) = await SendAsync(host, HttpMethod.Post,
            $"/tenants/{tenantId}/employees/{bmTargetId}/activation-link", bm);
        Assert.Equal(HttpStatusCode.OK, status);
        (status, _) = await SendAsync(host, HttpMethod.Delete,
            $"/tenants/{tenantId}/employees/{bmTargetId}/branches/{branchId}", bm);
        Assert.Equal(HttpStatusCode.OK, status);
    }

    /// <summary>A-M1: a plain member cannot change their own login
    /// mobile through the employee update endpoint (self was excepted
    /// from every peer/manager check), but may edit their display
    /// name and resubmit their current number; a manager (owner, and
    /// a Branch Manager for themself) can still change a mobile.</summary>
    [Fact]
    public async Task Self_update_is_name_only_mobile_needs_a_manager()
    {
        await using var host = await WebHttpHost.StartAsync();
        var ownerToken = await RegisterOwnerAsync(host);
        var (tenantId, storeId) = await CreateStoreAsync(host, ownerToken);
        var branchId = await SeedBranchAsync(host, tenantId, storeId, "Main", "main", isMain: true);
        await SeedEntitlementAsync(host, tenantId, limit: 20);
        var roles = await GetJsonAsync(host, $"/access/branches/{branchId}/roles", ownerToken);
        var cashierRole = RoleId(roles, "Cashier");
        var branchManagerRole = RoleId(roles, "Branch Manager");

        var (cashierId, cashierToken, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, cashierRole,
            "Cashier Self", "cashier-self@example.com", "03003330001");
        await ActivateAsync(host, cashierToken!, "CashierSelf123!");
        var cashier = await LoginAsync(host, "cashier-self@example.com", "CashierSelf123!");

        // Self mobile change: denied, coded, and the number is unchanged.
        var (status, body) = await SendAsync(host, HttpMethod.Patch,
            $"/tenants/{tenantId}/employees/{cashierId}", cashier,
            new { displayName = (string?)null, mobile = "03003330099" });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("employee.mobile_manager_only", body, StringComparison.Ordinal);
        var ownerList = await GetJsonAsync(host, $"/tenants/{tenantId}/employees", ownerToken);
        var row = ownerList.RootElement.EnumerateArray()
            .Single(e => e.GetProperty("userId").GetGuid() == cashierId);
        // Mobiles are stored normalized to E.164 (+92…) — see
        // CoreKit.Identity MobileValidator — so the list row carries the
        // canonical form of the 0300… number the employee was created with.
        Assert.Equal("+923003330001", row.GetProperty("mobile").GetString());

        // Self display-name edit still works, as does resubmitting the
        // current number in international spelling (not a change).
        (status, body) = await SendAsync(host, HttpMethod.Patch,
            $"/tenants/{tenantId}/employees/{cashierId}", cashier,
            new { displayName = "Cashier Renamed", mobile = "+923003330001" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Cashier Renamed", body, StringComparison.Ordinal);

        // Owner (manager authority) changes the cashier's mobile.
        (status, body) = await SendAsync(host, HttpMethod.Patch,
            $"/tenants/{tenantId}/employees/{cashierId}", ownerToken,
            new { displayName = (string?)null, mobile = "03003330002" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("+923003330002", body, StringComparison.Ordinal);

        // A Branch Manager holds manager authority for their own mobile.
        var (bmId, bmToken, _) = await CreateEmployeeAsync(
            host, ownerToken, tenantId, branchId, branchManagerRole,
            "Manager Self", "manager-self@example.com", "03003330003");
        await ActivateAsync(host, bmToken!, "ManagerSelf123!");
        var bm = await LoginAsync(host, "manager-self@example.com", "ManagerSelf123!");
        (status, _) = await SendAsync(host, HttpMethod.Patch,
            $"/tenants/{tenantId}/employees/{bmId}", bm,
            new { displayName = (string?)null, mobile = "03003330004" });
        Assert.Equal(HttpStatusCode.OK, status);
    }

    private static async Task<(Guid UserId, string? Token, string? CacheControl)>
        CreateEmployeeAsync(
            WebHttpHost host, string actorToken, Guid tenantId, Guid branchId,
            Guid roleId, string name, string email, string mobile)
    {
        var (status, body, cacheControl) = await SendWithHeadersAsync(
            host, HttpMethod.Post, $"/tenants/{tenantId}/employees", actorToken,
            new { displayName = name, email, mobile, branchId, roleId });
        Assert.True(status == HttpStatusCode.Created,
            $"create {email}: {(int)status} {body}");
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("employee").GetProperty("userId").GetGuid(),
            doc.RootElement.GetProperty("activationToken").GetString(),
            cacheControl);
    }

    private static async Task<(HttpStatusCode Status, string Body, string? CacheControl)>
        SendWithHeadersAsync(
            WebHttpHost host, HttpMethod method, string url, string? bearer,
            object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.CacheControl?.ToString());
    }

    private static Guid RoleId(JsonDocument roles, string name)
        => roles.RootElement.EnumerateArray()
            .Single(r => r.GetProperty("name").GetString() == name)
            .GetProperty("id").GetGuid();

    /// <summary>Actor-relative peer flags (review M6 residual) for one
    /// row of an employee list response.</summary>
    private static (bool TenantPeer, bool BranchPeer) PeerFlags(
        JsonDocument list, Guid userId)
    {
        var row = list.RootElement.EnumerateArray()
            .Single(e => e.GetProperty("userId").GetGuid() == userId);
        return (row.GetProperty("isTenantPeerManager").GetBoolean(),
            row.GetProperty("isBranchPeerManager").GetBoolean());
    }

    private static async Task<string> RegisterOwnerAsync(WebHttpHost host)
    {
        const string email = "employee-owner@example.com";
        const string password = "OwnerPass123!";
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/identity/auth/register", null,
            new { email, password, displayName = "Employee Owner", mobile = "03009990001" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        var inbox = host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var i = 0; i < 300 && token is null; i++)
        {
            token = inbox.Get(email);
            if (token is null) await Task.Delay(100);
        }
        Assert.NotNull(token);
        (status, _) = await SendAsync(host, HttpMethod.Post, "/identity/auth/verify-email", null,
            new { token });
        Assert.Equal(HttpStatusCode.NoContent, status);
        var preTenant = await LoginAsync(host, email, password);
        (status, body) = await SendAsync(host, HttpMethod.Post, "/onboarding/business", preTenant,
            new { name = "Employee Test Foods" });
        Assert.Equal(HttpStatusCode.Created, status);
        return await LoginAsync(host, email, password);
    }

    private static async Task<(Guid TenantId, Guid StoreId)> CreateStoreAsync(
        WebHttpHost host, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/store/", token,
            new { name = "Employee Test Foods", slug = "employee-test-foods" });
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("tenantId").GetGuid(),
            doc.RootElement.GetProperty("id").GetGuid());
    }

    private static async Task<Guid> SeedBranchAsync(
        WebHttpHost host, Guid tenantId, Guid storeId, string name, string code, bool isMain)
    {
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
        var branch = new StoreBranch
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            Name = name, Code = code, IsMain = isMain,
            Status = StoreBranchStatus.Active, CreatedAtUtc = DateTime.UtcNow
        };
        store.Branches.Add(branch);
        await store.SaveChangesAsync();
        return branch.Id;
    }

    private static async Task SeedEntitlementAsync(WebHttpHost host, Guid tenantId, int limit)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>();
        var now = DateTime.UtcNow;
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "EMPTEST", Name = "Employee Test",
            Visibility = PlanVisibility.Private,
            Status = PlanStatus.Published, CreatedAtUtc = now
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "Employee Test v1", MonthlyPrice = 0, AnnualPrice = 0,
            Currency = "PKR", Status = PlanStatus.Draft, CreatedAtUtc = now,
            EffectiveAtUtc = now, PublishedAtUtc = now
        };
        db.Features.Add(new SubscriptionFeature
        {
            Key = "store.max_employees_per_branch", Name = "Employees per branch",
            Type = EntitlementType.Numeric, Unit = "employees",
            UnlimitedAllowed = true, Active = true, CreatedAtUtc = now
        });
        db.Plans.Add(plan);
        db.PlanVersions.Add(version);
        db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = version.Id, FeatureKey = "store.max_employees_per_branch",
            NumericValue = limit
        });
        await db.SaveChangesAsync();
        version.Status = PlanStatus.Published;
        db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, Currency = "PKR",
            PlanNameSnapshot = plan.Name, PlanVersionNumber = 1,
            StartsAtUtc = now.AddDays(-1), CurrentPeriodStartsAtUtc = now.AddDays(-1),
            CurrentPeriodEndsAtUtc = now.AddDays(30)
        });
        await db.SaveChangesAsync();
    }

    private static async Task ActivateAsync(WebHttpHost host, string token, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/activate-employee", null, new { token, newPassword = password });
        Assert.True(status == HttpStatusCode.NoContent,
            $"activate-employee returned {(int)status}: {body}");
    }

    private static async Task<string> LoginAsync(WebHttpHost host, string email, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/identity/auth/login", null,
            new { email, password });
        Assert.True(status == HttpStatusCode.OK, $"login {email} returned {(int)status}: {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonDocument> GetJsonAsync(WebHttpHost host, string url, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get, url, token);
        Assert.True(status == HttpStatusCode.OK, $"GET {url} returned {(int)status}: {body}");
        return JsonDocument.Parse(body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        WebHttpHost host, HttpMethod method, string url, string? bearer, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
