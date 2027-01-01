using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Cli;

/// <summary>
/// Uploads files to a Cloudflare R2 bucket as <c>files/&lt;sha256&gt;</c> through its S3 API. The SHA-256 is part of the
/// request signature, so R2 refuses content that does not match its name.
/// </summary>
public sealed class R2Client
{
    private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private readonly HttpClient _http;
    private readonly string _bucketUrl;
    private readonly string _keyId;
    private readonly string _secret;

    /// <param name="http">Client for the requests.</param>
    /// <param name="bucketUrl"><c>https://&lt;account id&gt;.r2.cloudflarestorage.com/&lt;bucket&gt;</c></param>
    /// <param name="keyId">Access key id of an R2 API token with write access to this bucket.</param>
    /// <param name="secret">Secret access key of the token.</param>
    public R2Client(HttpClient http, string bucketUrl, string keyId, string secret)
    {
        if (!Uri.TryCreate(bucketUrl, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) || uri.AbsolutePath.Length < 2)
        {
            throw new CliUsageException("The R2 address must be https://<account id>.r2.cloudflarestorage.com/<bucket>.");
        }

        (_http, _bucketUrl, _keyId, _secret) = (http, bucketUrl.TrimEnd('/'), keyId, secret);
    }

    /// <summary>Uploads one file. Returns <c>false</c> when the bucket has it already.</summary>
    public async Task<bool> UploadAsync(ModPackageFile file, CancellationToken ct)
    {
        var uri = new Uri($"{_bucketUrl}/files/{file.File.Sha256}");
        using (HttpRequestMessage head = Request(HttpMethod.Head, uri, EmptySha256))
        using (HttpResponseMessage found = await _http.SendAsync(head, ct).ConfigureAwait(false))
        {
            if (found.IsSuccessStatusCode && found.Content.Headers.ContentLength == file.File.Size)
            {
                return false;
            }

            if (!found.IsSuccessStatusCode && found.StatusCode != HttpStatusCode.NotFound)
            {
                throw new HttpRequestException($"R2 refused the request ({(int)found.StatusCode}). Check the bucket address and the API token.");
            }
        }

        await using Stream content = file.Open();
        using HttpRequestMessage put = Request(HttpMethod.Put, uri, file.File.Sha256);
        put.Content = new StreamContent(content);
        put.Content.Headers.ContentLength = file.File.Size;
        put.Content.Headers.ContentType = new("application/octet-stream");
        put.Headers.CacheControl = new() { Public = true, MaxAge = TimeSpan.FromDays(365) };
        using HttpResponseMessage stored = await _http.SendAsync(put, ct).ConfigureAwait(false);
        if (!stored.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"R2 did not store {file.File.Path} ({(int)stored.StatusCode}).");
        }

        return true;
    }

    private HttpRequestMessage Request(HttpMethod method, Uri uri, string payloadSha256)
    {
        var request = new HttpRequestMessage(method, uri);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        request.Headers.TryAddWithoutValidation("x-amz-date", Timestamp(now));
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadSha256);
        request.Headers.TryAddWithoutValidation("Authorization", Authorization(method.Method, uri, payloadSha256, now, "auto", _keyId, _secret));
        return request;
    }

    /// <summary>The <c>Authorization</c> header of AWS Signature Version 4 for S3.</summary>
    public static string Authorization(string method, Uri uri, string payloadSha256, DateTimeOffset now, string region, string keyId, string secret)
    {
        const string SignedHeaders = "host;x-amz-content-sha256;x-amz-date";
        string time = Timestamp(now);
        string scope = $"{time[..8]}/{region}/s3/aws4_request";
        string request = $"{method}\n{uri.AbsolutePath}\n{uri.Query.TrimStart('?')}\nhost:{uri.Authority}\n" +
                         $"x-amz-content-sha256:{payloadSha256}\nx-amz-date:{time}\n\n{SignedHeaders}\n{payloadSha256}";
        string text = $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Sha256Helper.ComputeUtf8Hex(request)}";
        byte[] key = Encoding.UTF8.GetBytes("AWS4" + secret);
        foreach (string part in (string[])[time[..8], region, "s3", "aws4_request", text])
        {
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        }

        return $"AWS4-HMAC-SHA256 Credential={keyId}/{scope}, SignedHeaders={SignedHeaders}, Signature={Convert.ToHexStringLower(key)}";
    }

    private static string Timestamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
}
