using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;

namespace BucketDesk.Core;

public static class S3ClientFactory
{
    public static AWSCredentials GetCredentials(Account a)
    {
        switch (a.Kind)
        {
            case AccountKind.Anonymous:
                return new AnonymousAWSCredentials();
            case AccountKind.AwsProfile:
                var chain = new CredentialProfileStoreChain();
                if (chain.TryGetAWSCredentials(string.IsNullOrWhiteSpace(a.ProfileName) ? "default" : a.ProfileName, out var creds))
                    return creds;
                throw new InvalidOperationException($"Không tìm thấy profile AWS '{a.ProfileName}'.");
            default:
                if (string.IsNullOrWhiteSpace(a.AccessKeyId) || string.IsNullOrEmpty(a.SecretKey))
                    throw new InvalidOperationException($"Tài khoản '{a.Name}' thiếu access key hoặc secret key.");
                return string.IsNullOrEmpty(a.SessionToken)
                    ? new BasicAWSCredentials(a.AccessKeyId.Trim(), a.SecretKey.Trim())
                    : new SessionAWSCredentials(a.AccessKeyId.Trim(), a.SecretKey.Trim(), a.SessionToken.Trim());
        }
    }

    public static AmazonS3Config BuildConfig(Account a, string? regionOverride = null)
    {
        var region = string.IsNullOrWhiteSpace(regionOverride) ? a.Region : regionOverride;
        var cfg = new AmazonS3Config
        {
            Timeout = TimeSpan.FromMinutes(10),
            MaxErrorRetry = 4,
        };
        if (a.ChecksumOnlyWhenRequired)
        {
            cfg.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            cfg.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        if (!string.IsNullOrWhiteSpace(a.Endpoint) && a.Kind != AccountKind.AmazonS3)
        {
            var ep = a.Endpoint.Trim().Replace("{region}", region ?? "");
            if (!ep.Contains("://")) ep = "https://" + ep;
            cfg.ServiceURL = ep;
            cfg.AuthenticationRegion = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region;
            cfg.ForcePathStyle = a.ForcePathStyle;
        }
        else
        {
            cfg.RegionEndpoint = RegionEndpoint.GetBySystemName(string.IsNullOrWhiteSpace(region) ? "us-east-1" : region);
            cfg.ForcePathStyle = a.ForcePathStyle;
            cfg.UseAccelerateEndpoint = a.UseAccelerate;
            cfg.UseDualstackEndpoint = a.UseDualstack;
        }
        if (!string.IsNullOrWhiteSpace(a.ProxyHost))
        {
            cfg.ProxyHost = a.ProxyHost.Trim();
            cfg.ProxyPort = a.ProxyPort == 0 ? 8080 : a.ProxyPort;
            if (!string.IsNullOrEmpty(a.ProxyUser))
                cfg.ProxyCredentials = new NetworkCredential(a.ProxyUser, a.ProxyPassword);
        }
        if (a.IgnoreTlsErrors)
            cfg.HttpClientFactory = new InsecureHttpClientFactory(cfg);
        return cfg;
    }

    public static AmazonS3Client Create(Account a, string? regionOverride = null) =>
        new(GetCredentials(a), BuildConfig(a, regionOverride));

    private sealed class InsecureHttpClientFactory : HttpClientFactory
    {
        private readonly AmazonS3Config _cfg;
        public InsecureHttpClientFactory(AmazonS3Config cfg) => _cfg = cfg;

        public override HttpClient CreateHttpClient(IClientConfig clientConfig)
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AutomaticDecompression = DecompressionMethods.None,
            };
            if (!string.IsNullOrEmpty(_cfg.ProxyHost))
            {
                handler.Proxy = new WebProxy(_cfg.ProxyHost, _cfg.ProxyPort) { Credentials = _cfg.ProxyCredentials };
                handler.UseProxy = true;
            }
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }
}
