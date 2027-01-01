using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dastarkhwan.Web.Email;
using Dastarkhwan.Web.Media;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Media lifecycle Phase A+D over the real HTTP pipeline: display
/// naming on upload (tenant-slug prefix locked server-side),
/// public/private list separation, rename (auth, prefix lock,
/// physical URL unchanged, cross-tenant 404), proof privacy, and
/// weak-ETag 304 serving. Written under the owner gate (no test
/// execution in that program) — run with the suite.
/// </summary>
public sealed class MediaCentralizedHttpTests
{
    [Fact]
    public async Task Upload_list_separation_rename_and_etag()
    {
        await using var host = await WebHttpHost.StartAsync();
        var token = await RegisterOwnerAsync(host);
        var (status, body) = await SendAsync(host, HttpMethod.Post, "/store/", token,
            new { name = "Central Foods", slug = "central-foods" });
        Assert.Equal(HttpStatusCode.OK, status);

        // Upload a menu picture with a draft descriptive label: the
        // display name is slug-prefixed server-side, physical name
        // stays a GUID, dimensions/upload time/isPrivate answer.
        string dishUrl, dishDisplayName;
        (status, body) = await UploadAsync(host, token, Png(700, 500),
            "menu-item", descriptiveName: "Chicken Biryani");
        Assert.True(status == HttpStatusCode.OK, $"upload {(int)status}: {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            dishUrl = doc.RootElement.GetProperty("url").GetString()!;
            dishDisplayName = doc.RootElement.GetProperty("displayName").GetString()!;
            Assert.Matches(@"^/media/files/[0-9a-f]{32}/[0-9a-f]{32}\.png$", dishUrl);
            Assert.Matches(@"^central-foods-product-chicken-biryani-[0-9a-f]{6}\.png$",
                dishDisplayName);
            Assert.Equal("central-foods-product-",
                doc.RootElement.GetProperty("lockedPrefix").GetString());
            Assert.Equal("product",
                doc.RootElement.GetProperty("descriptivePurpose").GetString());
            Assert.Equal(700, doc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(500, doc.RootElement.GetProperty("height").GetInt32());
            Assert.False(doc.RootElement.GetProperty("isPrivate").GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("uploadedAtUtc", out _));
        }

        // Upload a payment proof: private, date-only display name,
        // client descriptive label never leaks into it.
        string proofUrl, proofDisplayName;
        (status, body) = await UploadAsync(host, token, Png(120, 90),
            "payment-proof", descriptiveName: "Sender Secret Name 5000");
        Assert.True(status == HttpStatusCode.OK, $"proof upload {(int)status}: {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            proofUrl = doc.RootElement.GetProperty("url").GetString()!;
            proofDisplayName = doc.RootElement.GetProperty("displayName").GetString()!;
            Assert.Matches(
                @"^central-foods-payment-proof-receipt-\d{4}-\d{2}-\d{2}-[0-9a-f]{6}\.png$",
                proofDisplayName);
            Assert.DoesNotContain("secret", proofDisplayName);
            Assert.Equal("central-foods-payment-proof-",
                doc.RootElement.GetProperty("lockedPrefix").GetString());
            Assert.True(doc.RootElement.GetProperty("isPrivate").GetBoolean());
        }

        // Separation: default/public list carries the dish, never
        // the proof; private list carries the proof, never the dish.
        var publicList = await GetJsonAsync(host, "/media/list", token);
        var publicUrls = publicList.RootElement.GetProperty("items")
            .EnumerateArray().Select(i => i.GetProperty("url").GetString()).ToArray();
        Assert.Contains(dishUrl, publicUrls);
        Assert.DoesNotContain(proofUrl, publicUrls);
        // Known-purpose item contract: isLegacy false, pickable
        // true in its scope, server-supplied lockedPrefix.
        var dishItem = publicList.RootElement.GetProperty("items")
            .EnumerateArray().Single(i => i.GetProperty("url").GetString() == dishUrl);
        Assert.Equal("menu-item", dishItem.GetProperty("purpose").GetString());
        Assert.False(dishItem.GetProperty("isLegacy").GetBoolean());
        Assert.True(dishItem.GetProperty("pickable").GetBoolean());
        Assert.Equal("central-foods-product-",
            dishItem.GetProperty("lockedPrefix").GetString());
        var privateList = await GetJsonAsync(host, "/media/list?scope=private", token);
        var privateUrls = privateList.RootElement.GetProperty("items")
            .EnumerateArray().Select(i => i.GetProperty("url").GetString()).ToArray();
        Assert.Contains(proofUrl, privateUrls);
        Assert.DoesNotContain(dishUrl, privateUrls);
        var proofItem = privateList.RootElement.GetProperty("items")
            .EnumerateArray().Single(i => i.GetProperty("url").GetString() == proofUrl);
        Assert.Equal("payment-proof", proofItem.GetProperty("purpose").GetString());
        Assert.False(proofItem.GetProperty("isLegacy").GetBoolean());
        Assert.True(proofItem.GetProperty("pickable").GetBoolean());
        Assert.Equal("central-foods-payment-proof-",
            proofItem.GetProperty("lockedPrefix").GetString());
        (status, _) = await SendAsync(host, HttpMethod.Get, "/media/list?scope=bogus", token);
        Assert.Equal(HttpStatusCode.BadRequest, status);

        // Proof privacy: anonymous read is the identical 404.
        using (var anon = await host.Client.GetAsync(proofUrl))
            Assert.Equal(HttpStatusCode.NotFound, anon.StatusCode);

        // Rename: descriptive words only; prefix locked; URL and
        // physical file unchanged and still serving.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            dishUrl + "/rename", token, new { displayName = "Special Biryani" });
        Assert.True(status == HttpStatusCode.OK, $"rename {(int)status}: {body}");
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(dishUrl, doc.RootElement.GetProperty("url").GetString());
            Assert.Matches(@"^central-foods-product-special-biryani-[0-9a-f]{6}\.png$",
                doc.RootElement.GetProperty("displayName").GetString()!);
            Assert.Equal("central-foods-product-",
                doc.RootElement.GetProperty("lockedPrefix").GetString());
        }
        using (var anon = await host.Client.GetAsync(dishUrl))
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);

        // Rename cannot forge another shop's prefix.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            dishUrl + "/rename", token,
            new { displayName = "other-shop-product-hacked-name.png" });
        Assert.Equal(HttpStatusCode.OK, status);
        using (var doc = JsonDocument.Parse(body))
            Assert.StartsWith("central-foods-product-",
                doc.RootElement.GetProperty("displayName").GetString());

        // Rename auth: anonymous refused; foreign scope is 404.
        (status, _) = await SendAsync(host, HttpMethod.Post,
            dishUrl + "/rename", null, new { displayName = "Nope" });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        var foreignRename =
            $"/media/files/{Guid.NewGuid():N}/{Guid.NewGuid():N}.png/rename";
        (status, _) = await SendAsync(host, HttpMethod.Post, foreignRename, token,
            new { displayName = "Nope" });
        Assert.Equal(HttpStatusCode.NotFound, status);

        // Proof rename is locked (review M2): descriptive words
        // can never be encoded into a receipt name; the date-only
        // generated name is unchanged afterwards.
        (status, body) = await SendAsync(host, HttpMethod.Post,
            proofUrl + "/rename", token,
            new { displayName = "Sender Secret 5000" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("media.proof_name_locked", body, StringComparison.Ordinal);
        privateList = await GetJsonAsync(host, "/media/list?scope=private", token);
        Assert.Contains(privateList.RootElement.GetProperty("items")
            .EnumerateArray(),
            i => i.GetProperty("url").GetString() == proofUrl
                && i.GetProperty("displayName").GetString() == proofDisplayName);

        // Legacy unknown-purpose image (no sidecar): private
        // scope only, purpose null + isPrivate, never public,
        // deletable from the private cleanup scope (review H2).
        var tenantScope = dishUrl.Split('/')[3];
        var legacyName = $"{Guid.NewGuid():N}.png";
        var legacyUrl = $"/media/files/{tenantScope}/{legacyName}";
        var storage = host.Services.GetRequiredService<IFileStorage>();
        await storage.SaveAsync($"{tenantScope}/{legacyName}", Png(40, 30));
        publicList = await GetJsonAsync(host, "/media/list?scope=public", token);
        Assert.DoesNotContain(publicList.RootElement.GetProperty("items")
            .EnumerateArray(), i => i.GetProperty("url").GetString() == legacyUrl);
        privateList = await GetJsonAsync(host, "/media/list?scope=private", token);
        var legacyItem = privateList.RootElement.GetProperty("items")
            .EnumerateArray()
            .Single(i => i.GetProperty("url").GetString() == legacyUrl);
        Assert.Equal(JsonValueKind.Null,
            legacyItem.GetProperty("purpose").ValueKind);
        Assert.True(legacyItem.GetProperty("isLegacy").GetBoolean());
        Assert.False(legacyItem.GetProperty("pickable").GetBoolean());
        Assert.Equal("central-foods-menu-item-",
            legacyItem.GetProperty("lockedPrefix").GetString());
        Assert.Equal(JsonValueKind.Null,
            legacyItem.GetProperty("uploadedAtUtc").ValueKind);
        Assert.True(legacyItem.GetProperty("isPrivate").GetBoolean());
        using (var anon = await host.Client.GetAsync(legacyUrl))
            Assert.Equal(HttpStatusCode.NotFound, anon.StatusCode);
        (status, _) = await SendAsync(host, HttpMethod.Delete, legacyUrl, token);
        Assert.Equal(HttpStatusCode.NoContent, status);

        // Legacy PDF (no purpose sidecar): explicit contract —
        // purpose stays null in the list (never relabelled
        // payment-proof), isLegacy true, pickable false,
        // isPrivate true, private scope only; rename is locked
        // and read/delete are proof-permission acts (the owner
        // holds it here).
        var legacyPdfName = $"{Guid.NewGuid():N}.pdf";
        var legacyPdfUrl = $"/media/files/{tenantScope}/{legacyPdfName}";
        await storage.SaveAsync($"{tenantScope}/{legacyPdfName}",
            System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 legacy receipt"));
        publicList = await GetJsonAsync(host, "/media/list?scope=public", token);
        Assert.DoesNotContain(publicList.RootElement.GetProperty("items")
            .EnumerateArray(), i => i.GetProperty("url").GetString() == legacyPdfUrl);
        privateList = await GetJsonAsync(host, "/media/list?scope=private", token);
        var legacyPdfItem = privateList.RootElement.GetProperty("items")
            .EnumerateArray()
            .Single(i => i.GetProperty("url").GetString() == legacyPdfUrl);
        Assert.Equal(JsonValueKind.Null,
            legacyPdfItem.GetProperty("purpose").ValueKind);
        Assert.True(legacyPdfItem.GetProperty("isLegacy").GetBoolean());
        Assert.False(legacyPdfItem.GetProperty("pickable").GetBoolean());
        Assert.True(legacyPdfItem.GetProperty("isPrivate").GetBoolean());
        using (var anon = await host.Client.GetAsync(legacyPdfUrl))
            Assert.Equal(HttpStatusCode.NotFound, anon.StatusCode);
        (status, body) = await SendAsync(host, HttpMethod.Post,
            legacyPdfUrl + "/rename", token, new { displayName = "Receipt" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("media.proof_name_locked", body, StringComparison.Ordinal);
        (status, _) = await SendAsync(host, HttpMethod.Delete, legacyPdfUrl, token);
        Assert.Equal(HttpStatusCode.NoContent, status);

        // Variant-fallback cache (review Low): a variant that was
        // never generated serves the original but NOT immutable;
        // a real variant keeps the immutable year.
        var stem = dishUrl[..^4];
        using (var anon = await host.Client.GetAsync(stem + "-1200.webp"))
        {
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);
            var cache = anon.Headers.CacheControl!.ToString();
            Assert.Contains("max-age=3600", cache, StringComparison.Ordinal);
            Assert.DoesNotContain("immutable", cache, StringComparison.Ordinal);
        }
        using (var anon = await host.Client.GetAsync(stem + "-320.webp"))
        {
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);
            Assert.Contains("immutable",
                anon.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        }

        // Weak ETag: exact, unweakened, list and "*" all 304.
        string etag;
        using (var anon = await host.Client.GetAsync(dishUrl))
        {
            Assert.Equal(HttpStatusCode.OK, anon.StatusCode);
            etag = anon.Headers.ETag!.ToString();
        }
        foreach (var header in new[]
        {
            etag, etag[2..], $"\"stale\", {etag}", "*",
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, dishUrl);
            request.Headers.TryAddWithoutValidation("If-None-Match", header);
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, dishUrl))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", "\"stale\"");
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // Delete of the unused dish removes it from the library.
        (status, _) = await SendAsync(host, HttpMethod.Delete, dishUrl, token);
        Assert.Equal(HttpStatusCode.NoContent, status);
        publicList = await GetJsonAsync(host, "/media/list?scope=public", token);
        Assert.DoesNotContain(publicList.RootElement.GetProperty("items")
            .EnumerateArray(), i => i.GetProperty("url").GetString() == dishUrl);
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Orange);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task<(HttpStatusCode Status, string Body)> UploadAsync(
        WebHttpHost host, string token, byte[] content, string purpose,
        string? descriptiveName = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "photo.png");
        form.Add(new StringContent(purpose), "purpose");
        if (descriptiveName is not null)
            form.Add(new StringContent(descriptiveName), "descriptiveName");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/media/upload")
        {
            Content = form
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await host.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> RegisterOwnerAsync(WebHttpHost host)
    {
        const string email = "central-owner@example.com";
        const string password = "OwnerPass123!";
        var (status, _) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/register", null,
            new { email, password, displayName = "Central Owner", mobile = "03009990004" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        var inbox = host.Services.GetRequiredService<DevEmailInbox>();
        string? token = null;
        for (var i = 0; i < 300 && token is null; i++)
        {
            token = inbox.Get(email);
            if (token is null) await Task.Delay(100);
        }
        Assert.NotNull(token);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/verify-email", null, new { token });
        Assert.Equal(HttpStatusCode.NoContent, status);
        var preTenant = await LoginAsync(host, email, password);
        (status, _) = await SendAsync(host, HttpMethod.Post,
            "/onboarding/business", preTenant, new { name = "Central Foods" });
        Assert.Equal(HttpStatusCode.Created, status);
        return await LoginAsync(host, email, password);
    }

    private static async Task<string> LoginAsync(WebHttpHost host, string email, string password)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Post,
            "/identity/auth/login", null, new { email, password });
        Assert.True(status == HttpStatusCode.OK, $"login {(int)status}: {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonDocument> GetJsonAsync(
        WebHttpHost host, string url, string token)
    {
        var (status, body) = await SendAsync(host, HttpMethod.Get, url, token);
        Assert.True(status == HttpStatusCode.OK, $"GET {url} {(int)status}: {body}");
        return JsonDocument.Parse(body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        WebHttpHost host, HttpMethod method, string url, string? bearer,
        object? body = null)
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
