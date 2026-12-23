using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Persistence;
using Dastarkhwan.Web.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// T4-01/T4-03/T4-04/T4-05/T4-06 (lane-12) over real HTTP, own host
/// like PlatformSupportHttpTests: one orchestrated POST /platform/staff
/// creates a sign-in-capable member (verification mail actually sent,
/// verify → platform login → /platform/access/me with roles +
/// mfaEnrolled), re-POST rolls forward merging roles, the member list
/// is searchable with flags, identity audit is readable, and a limited
/// staff token cannot create staff. Development posture (MFA optional,
/// D-145); the Production gates are the same code paths with
/// RequireConfirmedEmail/RequireMfa on.
/// </summary>
public sealed class PlatformStaffHttpTests : IAsyncLifetime
{
    private readonly WebHttpFixture _fx = new();
    private string _adminToken = string.Empty;

    private const string StaffEmail = "webhttp.staff@example.com";
    private const string StaffPassword = "WebHttp!Staff-2026";
    private const string StaffMobile = "03002220001";

    public async Task InitializeAsync()
    {
        await _fx.InitializeAsync();
        _adminToken = await EnrollAndLoginPlatformAdminAsync();
    }

    public async Task DisposeAsync() => await _fx.DisposeAsync();

    [Fact]
    public async Task Staff_creation_journey_member_list_audit_and_roll_forward()
    {
        // Admin /me reports the enrolled authenticator (T4-06).
        var (status, body) = await _fx.SendAsync(
            HttpMethod.Get, "/platform/access/me", _adminToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("isMember").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("mfaEnrolled").GetBoolean());
        }

        var supportRoleId = await CreatePlatformRoleAsync(
            "Support Reader", new[] { "access.assignments.read" });
        var auditRoleId = await CreatePlatformRoleAsync(
            "Audit Reader", new[] { "access.audit.read" });

        // No role chosen: refused, nothing created.
        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/platform/staff", _adminToken, new
        {
            email = "webhttp.norole@example.com", mobile = "03002220002",
            displayName = "No Role", password = StaffPassword,
            roleIds = Array.Empty<Guid>()
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);

        // One call: account + membership + role + verification mail.
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/staff", _adminToken, new
        {
            email = StaffEmail, mobile = StaffMobile,
            displayName = "WebHttp Staff", password = StaffPassword,
            roleIds = new[] { supportRoleId }
        });
        Assert.Equal(HttpStatusCode.Created, status);
        Guid staffId;
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("createdAccount").GetBoolean());
            staffId = root.GetProperty("user").GetProperty("userId").GetGuid();
            Assert.False(root.GetProperty("user").GetProperty("emailConfirmed").GetBoolean());
            Assert.True(root.GetProperty("user").GetProperty("mustChangePassword").GetBoolean());
            Assert.True(root.GetProperty("user").GetProperty("isPlatformMember").GetBoolean());
            Assert.Equal("Support Reader",
                root.GetProperty("roles")[0].GetProperty("name").GetString());
            var next = root.GetProperty("nextSteps");
            Assert.True(next.GetProperty("emailVerificationRequired").GetBoolean());
            Assert.True(next.GetProperty("verificationEmailSent").GetBoolean());
            Assert.True(next.GetProperty("mustChangePassword").GetBoolean());
            Assert.False(next.GetProperty("mfaEnrolled").GetBoolean());
            Assert.NotEmpty(next.GetProperty("messages").EnumerateArray());
            // M2 (final auth review 2026-12-23): queued is the truth,
            // never an unconditional "has been sent" claim.
            var nextMessages = string.Join("\n", next.GetProperty("messages")
                .EnumerateArray().Select(m => m.GetString()));
            Assert.Contains("A verification email is on its way.", nextMessages);
            Assert.DoesNotContain("has been sent", nextMessages);
        }

        // The verification mail really arrives (T4-01) and verifies.
        var inbox = _fx.Host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var attempt = 0; attempt < 300 && token is null; attempt++)
        {
            token = inbox.Get(StaffEmail);
            if (token is null) await Task.Delay(100);
        }
        Assert.False(string.IsNullOrWhiteSpace(token),
            "No verification token reached the DevEmailInbox for the new staff member.");
        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            "/identity/auth/verify-email", null, new { token });
        Assert.Equal(HttpStatusCode.NoContent, status);

        // The admin-set password is one-time (A-12): sign in, change
        // it, then the platform portal admits them. /me is
        // permission-true and reports MFA not enrolled.
        const string staffNewPassword = "WebHttp!Staff-New-2026";
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/identity/auth/login", null,
            new { email = StaffEmail, password = StaffPassword });
        Assert.Equal(HttpStatusCode.OK, status);
        string restrictedToken;
        using (var doc = JsonDocument.Parse(body))
            restrictedToken = doc.RootElement.GetProperty("accessToken").GetString()!;
        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            "/identity/auth/change-password", restrictedToken,
            new { currentPassword = StaffPassword, newPassword = staffNewPassword });
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.NoContent,
            $"change-password answered {(int)status}");

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            new { email = StaffEmail, password = staffNewPassword });
        Assert.Equal(HttpStatusCode.OK, status);
        string staffToken;
        using (var doc = JsonDocument.Parse(body))
            staffToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        (status, body) = await _fx.SendAsync(
            HttpMethod.Get, "/platform/access/me", staffToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("isMember").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("mfaEnrolled").GetBoolean());
            var permissions = doc.RootElement.GetProperty("permissions")
                .EnumerateArray().Select(p => p.GetString()).ToList();
            Assert.Contains("access.assignments.read", permissions);
            Assert.DoesNotContain("identity.users.create", permissions);
        }

        // REV-R2-03: assignments.read alone does not open the member
        // list — it carries email/mobile/MFA flags, so identity.users.read
        // is required too. The staff token holds only the former.
        (status, _) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/access/members", staffToken);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        // Member list (T4-03): searchable, flags + roles composed.
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/access/members?search=webhttp.staff", _adminToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("totalCount").GetInt32());
            var item = doc.RootElement.GetProperty("items")[0];
            Assert.Equal(staffId, item.GetProperty("userId").GetGuid());
            Assert.Equal("WebHttp Staff", item.GetProperty("displayName").GetString());
            Assert.True(item.GetProperty("isActive").GetBoolean());
            Assert.True(item.GetProperty("emailConfirmed").GetBoolean());
            Assert.False(item.GetProperty("mfaEnrolled").GetBoolean());
            Assert.Equal("Support Reader",
                item.GetProperty("roles")[0].GetProperty("name").GetString());
        }

        // Limited staff cannot create staff (missing two of three keys).
        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/platform/staff", staffToken, new
        {
            email = "webhttp.sneaky@example.com", mobile = "03002220003",
            displayName = "Sneaky", password = StaffPassword,
            roleIds = new[] { supportRoleId }
        });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/access/members?search=sneaky", _adminToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        // Roll-forward re-POST: same account, roles merged, 200.
        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/staff", _adminToken, new
        {
            email = StaffEmail, mobile = StaffMobile,
            displayName = "WebHttp Staff", password = StaffPassword,
            roleIds = new[] { auditRoleId }
        });
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.False(doc.RootElement.GetProperty("createdAccount").GetBoolean());
            var roleNames = doc.RootElement.GetProperty("roles")
                .EnumerateArray().Select(r => r.GetProperty("name").GetString()).ToList();
            Assert.Contains("Support Reader", roleNames);
            Assert.Contains("Audit Reader", roleNames);
            Assert.False(doc.RootElement.GetProperty("nextSteps")
                .GetProperty("emailVerificationRequired").GetBoolean());
        }

        // Identity audit (T4-05): the admin-create event is readable.
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/users/audit?eventType=identity.admin_user_created", _adminToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
        {
            var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Contains(items, i =>
                i.GetProperty("userId").GetGuid() == staffId
                && (i.GetProperty("detail").GetString() ?? string.Empty)
                    .StartsWith("actor:", StringComparison.Ordinal));
        }

        // REV-R2-01: a pending D-154 employee account (unconfirmed,
        // MustChangePassword, open activation token held by a tenant
        // manager) must not roll forward into platform staff — that
        // flag is not proof an admin created it. Seeded directly, the
        // exact state EmployeeAccountProvisioner leaves behind.
        var pendingId = Guid.NewGuid();
        const string pendingEmail = "webhttp.pending-employee@example.com";
        using (var scope = _fx.Host.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.Users.Add(new User
            {
                Id = pendingId, Email = pendingEmail,
                NormalizedEmail = IdentityNormalizer.NormalizeEmail(pendingEmail),
                Mobile = "+923002220009", NormalizedMobile = "+923002220009",
                PasswordHash = "hash", DisplayName = "Pending Employee",
                IsActive = true, EmailConfirmed = false,
                MustChangePassword = true, CreatedAt = DateTime.UtcNow
            });
            identity.AccountActivationTokens.Add(new AccountActivationToken
            {
                Id = Guid.NewGuid(), UserId = pendingId,
                TenantId = Guid.NewGuid(), CreatedByUserId = staffId,
                TokenHash = "webhttp-pending-hash",
                CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(3)
            });
            await identity.SaveChangesAsync();
        }

        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/platform/staff", _adminToken, new
        {
            email = pendingEmail, mobile = "03002220009",
            displayName = "Pending Employee", password = StaffPassword,
            roleIds = new[] { supportRoleId }
        });
        Assert.Equal(HttpStatusCode.Conflict, status);

        // The fragment membership leg refuses the same account.
        (status, _) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/access/members", _adminToken, new { userId = pendingId });
        Assert.Equal(HttpStatusCode.Conflict, status);

        // No membership or roles were granted.
        (status, body) = await _fx.SendAsync(HttpMethod.Get,
            "/platform/access/members?search=pending-employee", _adminToken);
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());

        // Tenant tokens are refused on the new surfaces.
        foreach (var url in new[] { "/platform/access/members", "/platform/users/audit" })
        {
            (status, _) = await _fx.SendAsync(HttpMethod.Get, url, _fx.TenantAToken);
            Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"{url} answered {(int)status} to a tenant token");
        }
    }

    private async Task<Guid> CreatePlatformRoleAsync(string name, string[] permissions)
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post,
            "/platform/access/roles", _adminToken,
            new { name, description = (string?)null, permissions });
        Assert.Equal(HttpStatusCode.Created, status);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private async Task<string> EnrollAndLoginPlatformAdminAsync()
    {
        var (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string sessionToken;
        using (var doc = JsonDocument.Parse(body))
            sessionToken = doc.RootElement.GetProperty("accessToken").GetString()!;

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/setup",
            sessionToken, PlatformCredentials());
        Assert.Equal(HttpStatusCode.OK, status);
        string enrollmentUri;
        using (var doc = JsonDocument.Parse(body))
            enrollmentUri = doc.RootElement.GetProperty("enrollmentUri").GetString()!;
        var secret = Regex.Match(enrollmentUri, "[?&]secret=([^&]+)").Groups[1].Value;
        Assert.False(string.IsNullOrWhiteSpace(secret));

        (status, _) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/mfa/confirm", null,
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 0)));
        Assert.Equal(HttpStatusCode.OK, status);

        (status, body) = await _fx.SendAsync(HttpMethod.Post, "/platform/auth/login", null,
            PlatformCredentials(Totp.ComputeCode(secret, stepOffset: 1)));
        Assert.Equal(HttpStatusCode.OK, status);
        using var login = JsonDocument.Parse(body);
        return login.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static object PlatformCredentials(string? code = null)
        => code is null
            ? new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword }
            : new { email = WebHttpSeed.PlatformAdminEmail, password = WebHttpSeed.PlatformAdminPassword, code };
}
