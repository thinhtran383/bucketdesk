using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.S3;
using Amazon.S3.Model;

namespace BucketDesk.Core;

/// <summary>Đọc / ghi cấu hình bucket. CORS và Lifecycle dùng JSON giống AWS CLI (s3api) để sửa trực tiếp.</summary>
public static class BucketConfig
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private static bool IsMissing(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotFound ||
        ex.ErrorCode is "NoSuchCORSConfiguration" or "NoSuchLifecycleConfiguration" or "NoSuchBucketPolicy" or "NoSuchWebsiteConfiguration"
            or "ServerSideEncryptionConfigurationNotFoundError" or "ObjectLockConfigurationNotFoundError" or "NoSuchPublicAccessBlockConfiguration"
            or "NoSuchTagSet" or "OwnershipControlsNotFoundError";

    // ── Policy ──
    public static async Task<string> GetPolicyAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var p = (await c.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = bucket }, ct)).Policy ?? "";
            // Vài dịch vụ trả lỗi XML với mã 200 khi bucket chưa có policy.
            if (p.TrimStart().StartsWith("<")) return "";
            return PrettyJson(p);
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return ""; }
    }

    public static async Task PutPolicyAsync(S3Service s, string bucket, string policyJson, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        if (string.IsNullOrWhiteSpace(policyJson))
        {
            await c.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = bucket }, ct);
            return;
        }
        JsonNode.Parse(policyJson); // ném lỗi nếu JSON sai
        await c.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = bucket, Policy = policyJson }, ct);
    }

    public static string PolicyTemplatePublicRead(string bucket, string prefix = "") => PrettyJson("""
        {"Version":"2012-10-17","Statement":[{"Sid":"PublicRead","Effect":"Allow","Principal":"*","Action":["s3:GetObject"],"Resource":["arn:aws:s3:::__B__/__P__*"]}]}
        """.Replace("__B__", bucket).Replace("__P__", prefix));

    public static string PolicyTemplateHttpsOnly(string bucket) => PrettyJson("""
        {"Version":"2012-10-17","Statement":[{"Sid":"DenyInsecureTransport","Effect":"Deny","Principal":"*","Action":"s3:*","Resource":["arn:aws:s3:::__B__","arn:aws:s3:::__B__/*"],"Condition":{"Bool":{"aws:SecureTransport":"false"}}}]}
        """.Replace("__B__", bucket));

    public static string PolicyTemplateShareWithAccount(string bucket, string accountId) => PrettyJson("""
        {"Version":"2012-10-17","Statement":[{"Sid":"ShareRead","Effect":"Allow","Principal":{"AWS":"arn:aws:iam::__A__:root"},"Action":["s3:ListBucket","s3:GetObject"],"Resource":["arn:aws:s3:::__B__","arn:aws:s3:::__B__/*"]}]}
        """.Replace("__B__", bucket).Replace("__A__", accountId));

    public static string PrettyJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try { return JsonNode.Parse(json)!.ToJsonString(Pretty); } catch { return json; }
    }

    // ── CORS ──
    public static async Task<string> GetCorsJsonAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var r = await c.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucket }, ct);
            return CorsToJson(r.Configuration?.Rules ?? new List<CORSRule>());
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return ""; }
    }

    public static async Task PutCorsJsonAsync(S3Service s, string bucket, string json, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var rules = CorsFromJson(json);
        if (rules.Count == 0) await c.DeleteCORSConfigurationAsync(new DeleteCORSConfigurationRequest { BucketName = bucket }, ct);
        else await c.PutCORSConfigurationAsync(new PutCORSConfigurationRequest { BucketName = bucket, Configuration = new CORSConfiguration { Rules = rules } }, ct);
    }

    public static string CorsToJson(IEnumerable<CORSRule> rules)
    {
        var arr = new JsonArray();
        foreach (var r in rules)
        {
            var o = new JsonObject();
            if (!string.IsNullOrEmpty(r.Id)) o["ID"] = r.Id;
            o["AllowedHeaders"] = Arr(r.AllowedHeaders);
            o["AllowedMethods"] = Arr(r.AllowedMethods);
            o["AllowedOrigins"] = Arr(r.AllowedOrigins);
            o["ExposeHeaders"] = Arr(r.ExposeHeaders);
            if (r.MaxAgeSeconds is int m) o["MaxAgeSeconds"] = m;
            arr.Add(o);
        }
        return arr.ToJsonString(Pretty);
    }

    public static List<CORSRule> CorsFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        var node = JsonNode.Parse(json);
        var arr = node as JsonArray ?? node?["CORSRules"] as JsonArray ?? throw new FormatException("CORS phải là mảng JSON các quy tắc.");
        return arr.Select(n => n!.AsObject()).Select(o => new CORSRule
        {
            Id = Str(o, "ID"),
            AllowedHeaders = Strs(o, "AllowedHeaders"),
            AllowedMethods = Strs(o, "AllowedMethods").Select(m => m.ToUpperInvariant()).ToList(),
            AllowedOrigins = Strs(o, "AllowedOrigins"),
            ExposeHeaders = Strs(o, "ExposeHeaders"),
            MaxAgeSeconds = Int(o, "MaxAgeSeconds"),
        }).ToList();
    }

    public const string CorsTemplate = """
        [
          {
            "AllowedHeaders": ["*"],
            "AllowedMethods": ["GET", "HEAD"],
            "AllowedOrigins": ["*"],
            "ExposeHeaders": ["ETag"],
            "MaxAgeSeconds": 3000
          }
        ]
        """;

    // ── Lifecycle ──
    public static async Task<string> GetLifecycleJsonAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var r = await c.GetLifecycleConfigurationAsync(new GetLifecycleConfigurationRequest { BucketName = bucket }, ct);
            return LifecycleToJson(r.Configuration?.Rules ?? new List<LifecycleRule>());
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return ""; }
    }

    public static async Task PutLifecycleJsonAsync(S3Service s, string bucket, string json, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var rules = LifecycleFromJson(json);
        if (rules.Count == 0) await c.DeleteLifecycleConfigurationAsync(new DeleteLifecycleConfigurationRequest { BucketName = bucket }, ct);
        else await c.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest { BucketName = bucket, Configuration = new LifecycleConfiguration { Rules = rules } }, ct);
    }

    public static string LifecycleToJson(IEnumerable<LifecycleRule> rules)
    {
        var arr = new JsonArray();
        foreach (var r in rules)
        {
            var o = new JsonObject();
            if (!string.IsNullOrEmpty(r.Id)) o["ID"] = r.Id;
            o["Status"] = r.Status?.Value ?? "Enabled";
            var f = new JsonObject();
            if (r.Filter != null)
            {
                switch (r.Filter.LifecycleFilterPredicate)
                {
                    case LifecyclePrefixPredicate pp: f["Prefix"] = pp.Prefix ?? ""; break;
                    case LifecycleTagPredicate tp: f["Tag"] = new JsonObject { ["Key"] = tp.Tag?.Key, ["Value"] = tp.Tag?.Value }; break;
                    case LifecycleObjectSizeGreaterThanPredicate gp: f["ObjectSizeGreaterThan"] = gp.ObjectSizeGreaterThan; break;
                    case LifecycleObjectSizeLessThanPredicate lp: f["ObjectSizeLessThan"] = lp.ObjectSizeLessThan; break;
                    case LifecycleAndOperator ao:
                        var aj = new JsonObject();
                        var tagList = new JsonArray();
                        foreach (var op in ao.Operands ?? new List<LifecycleFilterPredicate>())
                        {
                            if (op is LifecyclePrefixPredicate p2) aj["Prefix"] = p2.Prefix ?? "";
                            else if (op is LifecycleTagPredicate t2) tagList.Add(new JsonObject { ["Key"] = t2.Tag?.Key, ["Value"] = t2.Tag?.Value });
                            else if (op is LifecycleObjectSizeGreaterThanPredicate g2) aj["ObjectSizeGreaterThan"] = g2.ObjectSizeGreaterThan;
                            else if (op is LifecycleObjectSizeLessThanPredicate l2) aj["ObjectSizeLessThan"] = l2.ObjectSizeLessThan;
                        }
                        if (tagList.Count > 0) aj["Tags"] = tagList;
                        f["And"] = aj;
                        break;
                }
                if (r.Filter.Prefix != null) f["Prefix"] = r.Filter.Prefix;
                if (r.Filter.Tag != null) f["Tag"] = new JsonObject { ["Key"] = r.Filter.Tag.Key, ["Value"] = r.Filter.Tag.Value };
                if (r.Filter.ObjectSizeGreaterThan is long g) f["ObjectSizeGreaterThan"] = g;
                if (r.Filter.ObjectSizeLessThan is long l) f["ObjectSizeLessThan"] = l;
                if (r.Filter.And != null)
                {
                    var a = new JsonObject();
                    if (r.Filter.And.Prefix != null) a["Prefix"] = r.Filter.And.Prefix;
                    if (r.Filter.And.Tags is { Count: > 0 } tags)
                        a["Tags"] = new JsonArray(tags.Select(t => (JsonNode)new JsonObject { ["Key"] = t.Key, ["Value"] = t.Value }).ToArray());
                    if (r.Filter.And.ObjectSizeGreaterThan is long ag) a["ObjectSizeGreaterThan"] = ag;
                    if (r.Filter.And.ObjectSizeLessThan is long al) a["ObjectSizeLessThan"] = al;
                    f["And"] = a;
                }
            }
            else if (r.Prefix != null) f["Prefix"] = r.Prefix;
            o["Filter"] = f;
            if (r.Expiration != null)
            {
                var e = new JsonObject();
                if (r.Expiration.Days is int d && d > 0) e["Days"] = d;
                if (r.Expiration.Date is DateTime dt && dt > DateTime.MinValue) e["Date"] = dt.ToString("yyyy-MM-dd");
                if (r.Expiration.ExpiredObjectDeleteMarker == true) e["ExpiredObjectDeleteMarker"] = true;
                if (e.Count > 0) o["Expiration"] = e;
            }
            if (r.Transitions is { Count: > 0 })
                o["Transitions"] = new JsonArray(r.Transitions.Select(t =>
                {
                    var j = new JsonObject();
                    if (t.Days is int d) j["Days"] = d;
                    if (t.Date is DateTime dt && dt > DateTime.MinValue) j["Date"] = dt.ToString("yyyy-MM-dd");
                    j["StorageClass"] = t.StorageClass?.Value;
                    return (JsonNode)j;
                }).ToArray());
            if (r.NoncurrentVersionExpiration != null)
            {
                var j = new JsonObject();
                if (r.NoncurrentVersionExpiration.NoncurrentDays is int nd) j["NoncurrentDays"] = nd;
                if (r.NoncurrentVersionExpiration.NewerNoncurrentVersions is int nn) j["NewerNoncurrentVersions"] = nn;
                o["NoncurrentVersionExpiration"] = j;
            }
            if (r.NoncurrentVersionTransitions is { Count: > 0 })
                o["NoncurrentVersionTransitions"] = new JsonArray(r.NoncurrentVersionTransitions.Select(t =>
                {
                    var j = new JsonObject();
                    if (t.NoncurrentDays is int nd) j["NoncurrentDays"] = nd;
                    if (t.NewerNoncurrentVersions is int nn) j["NewerNoncurrentVersions"] = nn;
                    j["StorageClass"] = t.StorageClass?.Value;
                    return (JsonNode)j;
                }).ToArray());
            if (r.AbortIncompleteMultipartUpload?.DaysAfterInitiation is int ab)
                o["AbortIncompleteMultipartUpload"] = new JsonObject { ["DaysAfterInitiation"] = ab };
            arr.Add(o);
        }
        return new JsonObject { ["Rules"] = arr }.ToJsonString(Pretty);
    }

    public static List<LifecycleRule> LifecycleFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        var node = JsonNode.Parse(json);
        var arr = node as JsonArray ?? node?["Rules"] as JsonArray ?? throw new FormatException("Lifecycle phải có dạng {\"Rules\": [...]}.");
        var list = new List<LifecycleRule>();
        foreach (var o in arr.Select(n => n!.AsObject()))
        {
            var r = new LifecycleRule
            {
                Id = Str(o, "ID"),
                Status = new LifecycleRuleStatus(Str(o, "Status") ?? "Enabled"),
            };
            var f = o["Filter"] as JsonObject;
            r.Filter = new LifecycleFilter();
            if (f == null || f.Count == 0) r.Filter.Prefix = Str(o, "Prefix") ?? "";
            else
            {
                if (f["Prefix"] != null) r.Filter.Prefix = Str(f, "Prefix");
                if (f["Tag"] is JsonObject t) r.Filter.Tag = new Tag { Key = Str(t, "Key"), Value = Str(t, "Value") };
                if (f["ObjectSizeGreaterThan"] != null) r.Filter.ObjectSizeGreaterThan = Long(f, "ObjectSizeGreaterThan");
                if (f["ObjectSizeLessThan"] != null) r.Filter.ObjectSizeLessThan = Long(f, "ObjectSizeLessThan");
                if (f["And"] is JsonObject a)
                {
                    r.Filter.And = new LifecycleRuleAndOperator
                    {
                        Prefix = Str(a, "Prefix"),
                        ObjectSizeGreaterThan = a["ObjectSizeGreaterThan"] != null ? Long(a, "ObjectSizeGreaterThan") : null,
                        ObjectSizeLessThan = a["ObjectSizeLessThan"] != null ? Long(a, "ObjectSizeLessThan") : null,
                        Tags = (a["Tags"] as JsonArray)?.Select(x => new Tag { Key = Str(x!.AsObject(), "Key"), Value = Str(x!.AsObject(), "Value") }).ToList(),
                    };
                }
            }
            if (o["Expiration"] is JsonObject e)
            {
                r.Expiration = new LifecycleRuleExpiration();
                if (e["Days"] != null) r.Expiration.Days = Int(e, "Days");
                if (e["Date"] != null) r.Expiration.Date = DateTime.SpecifyKind(DateTime.Parse(Str(e, "Date")!, CultureInfo.InvariantCulture).Date, DateTimeKind.Utc);
                if (e["ExpiredObjectDeleteMarker"] != null) r.Expiration.ExpiredObjectDeleteMarker = e["ExpiredObjectDeleteMarker"]!.GetValue<bool>();
            }
            if (o["Transitions"] is JsonArray ts)
                r.Transitions = ts.Select(x => x!.AsObject()).Select(t => new LifecycleTransition
                {
                    Days = t["Days"] != null ? Int(t, "Days") : null,
                    Date = t["Date"] != null ? DateTime.SpecifyKind(DateTime.Parse(Str(t, "Date")!, CultureInfo.InvariantCulture).Date, DateTimeKind.Utc) : null,
                    StorageClass = new S3StorageClass(Str(t, "StorageClass") ?? "GLACIER"),
                }).ToList();
            if (o["NoncurrentVersionExpiration"] is JsonObject ne)
                r.NoncurrentVersionExpiration = new LifecycleRuleNoncurrentVersionExpiration
                {
                    NoncurrentDays = ne["NoncurrentDays"] != null ? Int(ne, "NoncurrentDays") : null,
                    NewerNoncurrentVersions = ne["NewerNoncurrentVersions"] != null ? Int(ne, "NewerNoncurrentVersions") : null,
                };
            if (o["NoncurrentVersionTransitions"] is JsonArray nts)
                r.NoncurrentVersionTransitions = nts.Select(x => x!.AsObject()).Select(t => new LifecycleRuleNoncurrentVersionTransition
                {
                    NoncurrentDays = t["NoncurrentDays"] != null ? Int(t, "NoncurrentDays") : null,
                    NewerNoncurrentVersions = t["NewerNoncurrentVersions"] != null ? Int(t, "NewerNoncurrentVersions") : null,
                    StorageClass = new S3StorageClass(Str(t, "StorageClass") ?? "GLACIER"),
                }).ToList();
            if (o["AbortIncompleteMultipartUpload"] is JsonObject ab)
                r.AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload { DaysAfterInitiation = Int(ab, "DaysAfterInitiation") };
            list.Add(r);
        }
        return list;
    }

    public const string LifecycleTemplate = """
        {
          "Rules": [
            {
              "ID": "xoa-log-cu",
              "Status": "Enabled",
              "Filter": { "Prefix": "logs/" },
              "Transitions": [ { "Days": 30, "StorageClass": "STANDARD_IA" } ],
              "Expiration": { "Days": 365 },
              "NoncurrentVersionExpiration": { "NoncurrentDays": 30 },
              "AbortIncompleteMultipartUpload": { "DaysAfterInitiation": 7 }
            }
          ]
        }
        """;

    // ── Website ──
    public sealed class WebsiteSettings
    {
        public bool Enabled { get; set; }
        public string IndexDocument { get; set; } = "index.html";
        public string ErrorDocument { get; set; } = "";
        public string RedirectAllHost { get; set; } = "";
        public string RedirectAllProtocol { get; set; } = "";
    }

    public static async Task<WebsiteSettings> GetWebsiteAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var w = (await c.GetBucketWebsiteAsync(new GetBucketWebsiteRequest { BucketName = bucket }, ct)).WebsiteConfiguration;
            return new WebsiteSettings
            {
                Enabled = true,
                IndexDocument = w?.IndexDocumentSuffix ?? "",
                ErrorDocument = w?.ErrorDocument ?? "",
                RedirectAllHost = w?.RedirectAllRequestsTo?.HostName ?? "",
                RedirectAllProtocol = w?.RedirectAllRequestsTo?.Protocol ?? "",
            };
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return new WebsiteSettings(); }
    }

    public static async Task PutWebsiteAsync(S3Service s, string bucket, WebsiteSettings w, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        if (!w.Enabled)
        {
            await c.DeleteBucketWebsiteAsync(new DeleteBucketWebsiteRequest { BucketName = bucket }, ct);
            return;
        }
        var cfg = new WebsiteConfiguration();
        if (!string.IsNullOrWhiteSpace(w.RedirectAllHost))
            cfg.RedirectAllRequestsTo = new RoutingRuleRedirect { HostName = w.RedirectAllHost.Trim(), Protocol = string.IsNullOrWhiteSpace(w.RedirectAllProtocol) ? null : w.RedirectAllProtocol };
        else
        {
            cfg.IndexDocumentSuffix = string.IsNullOrWhiteSpace(w.IndexDocument) ? "index.html" : w.IndexDocument.Trim();
            if (!string.IsNullOrWhiteSpace(w.ErrorDocument)) cfg.ErrorDocument = w.ErrorDocument.Trim();
        }
        await c.PutBucketWebsiteAsync(new PutBucketWebsiteRequest { BucketName = bucket, WebsiteConfiguration = cfg }, ct);
    }

    public static async Task<string> WebsiteEndpointAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        if (!s.IsAmazon) return "";
        var region = await s.GetBucketRegionAsync(bucket, ct);
        // Một số region dùng dấu "-" thay vì ".", dùng dạng "." là dạng mới cho phần lớn region.
        return $"http://{bucket}.s3-website.{region}.amazonaws.com";
    }

    // ── Logging ──
    public static async Task<(string TargetBucket, string TargetPrefix)> GetLoggingAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var r = await c.GetBucketLoggingAsync(new GetBucketLoggingRequest { BucketName = bucket }, ct);
        return (r.BucketLoggingConfig?.TargetBucketName ?? "", r.BucketLoggingConfig?.TargetPrefix ?? "");
    }

    /// <summary>Bật/tắt server access log. Nếu bucket đích chưa cho phép ghi log, tự cấp quyền (policy cho
    /// logging.s3.amazonaws.com, hoặc ACL cho nhóm Log Delivery với bucket kiểu cũ) rồi thử lại.</summary>
    public static async Task PutLoggingAsync(S3Service s, string bucket, string targetBucket, string targetPrefix, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var cfg = string.IsNullOrWhiteSpace(targetBucket)
            ? new S3BucketLoggingConfig()
            : new S3BucketLoggingConfig { TargetBucketName = targetBucket.Trim(), TargetPrefix = targetPrefix ?? "" };
        var req = new PutBucketLoggingRequest { BucketName = bucket, LoggingConfig = cfg };
        try
        {
            await c.PutBucketLoggingAsync(req, ct);
        }
        catch (AmazonS3Exception ex) when (!string.IsNullOrWhiteSpace(targetBucket) &&
                                           (ex.ErrorCode == "InvalidTargetBucketForLogging" || ex.Message.Contains("log-delivery", StringComparison.OrdinalIgnoreCase)))
        {
            await GrantLogDeliveryAsync(s, targetBucket.Trim(), targetPrefix ?? "", bucket, ct);
            await c.PutBucketLoggingAsync(req, ct);
        }
    }

    private static async Task GrantLogDeliveryAsync(S3Service s, string target, string prefix, string source, CancellationToken ct)
    {
        var acl = await s.GetBucketAclAsync(target, ct);
        // Bucket kiểu cũ (còn dùng ACL) và nhiều dịch vụ tương thích: cấp quyền cho nhóm Log Delivery.
        try
        {
            foreach (var perm in new[] { "WRITE", "READ_ACP" })
                if (!acl.Grants.Any(g => g.Id == AclGrant.LogDelivery && g.Permission == perm))
                    acl.Grants.Add(new AclGrant { Kind = GranteeKind.Group, Id = AclGrant.LogDelivery, Permission = perm });
            await s.PutBucketAclAsync(target, acl, ct);
            return;
        }
        catch (AmazonS3Exception) { /* ACL bị tắt (mặc định với bucket mới trên AWS): dùng bucket policy */ }
        var existing = await GetPolicyAsync(s, target, ct);
        var root = string.IsNullOrWhiteSpace(existing)
            ? new JsonObject { ["Version"] = "2012-10-17", ["Statement"] = new JsonArray() }
            : JsonNode.Parse(existing)!.AsObject();
        var stmts = root["Statement"] as JsonArray ?? new JsonArray();
        root["Statement"] = stmts;
        stmts.Add(new JsonObject
        {
            ["Sid"] = "S3ServerAccessLogs-" + source,
            ["Effect"] = "Allow",
            ["Principal"] = new JsonObject { ["Service"] = "logging.s3.amazonaws.com" },
            ["Action"] = "s3:PutObject",
            ["Resource"] = $"arn:aws:s3:::{target}/{prefix}*",
        });
        await PutPolicyAsync(s, target, root.ToJsonString(), ct);
    }

    // ── Versioning ──
    public static async Task<string> GetVersioningAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var r = await c.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucket }, ct);
        return r.VersioningConfig?.Status?.Value ?? "Off";
    }

    public static async Task PutVersioningAsync(S3Service s, string bucket, bool enabled, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        await c.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = enabled ? VersionStatus.Enabled : VersionStatus.Suspended },
        }, ct);
    }

    // ── Mã hoá mặc định ──
    public static async Task<(string Algorithm, string KmsKeyId, bool BucketKey)> GetEncryptionAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var r = await c.GetBucketEncryptionAsync(new GetBucketEncryptionRequest { BucketName = bucket }, ct);
            var rule = r.ServerSideEncryptionConfiguration?.ServerSideEncryptionRules?.FirstOrDefault();
            return (rule?.ServerSideEncryptionByDefault?.ServerSideEncryptionAlgorithm?.Value ?? "",
                    rule?.ServerSideEncryptionByDefault?.ServerSideEncryptionKeyManagementServiceKeyId ?? "",
                    rule?.BucketKeyEnabled == true);
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return ("", "", false); }
    }

    public static async Task PutEncryptionAsync(S3Service s, string bucket, string algorithm, string? kmsKeyId, bool bucketKey, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        if (string.IsNullOrEmpty(algorithm))
        {
            await c.DeleteBucketEncryptionAsync(new DeleteBucketEncryptionRequest { BucketName = bucket }, ct);
            return;
        }
        await c.PutBucketEncryptionAsync(new PutBucketEncryptionRequest
        {
            BucketName = bucket,
            ServerSideEncryptionConfiguration = new ServerSideEncryptionConfiguration
            {
                ServerSideEncryptionRules = new List<ServerSideEncryptionRule>
                {
                    new()
                    {
                        BucketKeyEnabled = algorithm.StartsWith("aws:kms") ? bucketKey : null,
                        ServerSideEncryptionByDefault = new ServerSideEncryptionByDefault
                        {
                            ServerSideEncryptionAlgorithm = new ServerSideEncryptionMethod(algorithm),
                            ServerSideEncryptionKeyManagementServiceKeyId = string.IsNullOrWhiteSpace(kmsKeyId) ? null : kmsKeyId.Trim(),
                        },
                    },
                },
            },
        }, ct);
    }

    // ── Requester pays / Accelerate ──
    public static async Task<bool> GetRequesterPaysAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var r = await c.GetBucketRequestPaymentAsync(new GetBucketRequestPaymentRequest { BucketName = bucket }, ct);
        return r.Payer == "Requester";
    }

    public static async Task PutRequesterPaysAsync(S3Service s, string bucket, bool on, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        await c.PutBucketRequestPaymentAsync(new PutBucketRequestPaymentRequest
        {
            BucketName = bucket, RequestPaymentConfiguration = new RequestPaymentConfiguration { Payer = on ? "Requester" : "BucketOwner" },
        }, ct);
    }

    public static async Task<bool> GetAccelerateAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        var r = await c.GetBucketAccelerateConfigurationAsync(new GetBucketAccelerateConfigurationRequest { BucketName = bucket }, ct);
        return r.Status?.Value == "Enabled";
    }

    public static async Task PutAccelerateAsync(S3Service s, string bucket, bool on, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        await c.PutBucketAccelerateConfigurationAsync(new PutBucketAccelerateConfigurationRequest
        {
            BucketName = bucket, AccelerateConfiguration = new AccelerateConfiguration { Status = on ? BucketAccelerateStatus.Enabled : BucketAccelerateStatus.Suspended },
        }, ct);
    }

    // ── Public access block ──
    public static async Task<bool[]> GetPublicAccessBlockAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var p = (await c.GetPublicAccessBlockAsync(new GetPublicAccessBlockRequest { BucketName = bucket }, ct)).PublicAccessBlockConfiguration;
            return new[] { p?.BlockPublicAcls == true, p?.IgnorePublicAcls == true, p?.BlockPublicPolicy == true, p?.RestrictPublicBuckets == true };
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return new bool[4]; }
    }

    public static async Task PutPublicAccessBlockAsync(S3Service s, string bucket, bool[] v, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        if (v.All(x => !x))
        {
            await c.DeletePublicAccessBlockAsync(new DeletePublicAccessBlockRequest { BucketName = bucket }, ct);
            return;
        }
        await c.PutPublicAccessBlockAsync(new PutPublicAccessBlockRequest
        {
            BucketName = bucket,
            PublicAccessBlockConfiguration = new PublicAccessBlockConfiguration
            {
                BlockPublicAcls = v[0], IgnorePublicAcls = v[1], BlockPublicPolicy = v[2], RestrictPublicBuckets = v[3],
            },
        }, ct);
    }

    // ── Object Lock (retention mặc định) ──
    public static async Task<string> GetObjectLockAsync(S3Service s, string bucket, CancellationToken ct = default)
    {
        var c = await s.ClientForAsync(bucket, ct);
        try
        {
            var r = (await c.GetObjectLockConfigurationAsync(new GetObjectLockConfigurationRequest { BucketName = bucket }, ct)).ObjectLockConfiguration;
            if (r?.ObjectLockEnabled?.Value != "Enabled") return "Tắt";
            var d = r.Rule?.DefaultRetention;
            if (d == null) return "Bật (không có retention mặc định)";
            return $"Bật, mặc định {d.Mode?.Value} {(d.Days is int days ? days + " ngày" : d.Years + " năm")}";
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex)) { return "Tắt"; }
    }

    // ── helpers ──
    private static JsonArray Arr(IEnumerable<string>? xs) => new((xs ?? Enumerable.Empty<string>()).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
    private static string? Str(JsonObject o, string name) => o[name]?.GetValue<string>();
    private static List<string> Strs(JsonObject o, string name) => o[name] switch
    {
        JsonArray a => a.Select(x => x!.GetValue<string>()).ToList(),
        JsonValue v => new List<string> { v.GetValue<string>() },
        _ => new List<string>(),
    };
    private static int? Int(JsonObject o, string name) => o[name] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : int.Parse(v.GetValue<string>())) : null;
    private static long? Long(JsonObject o, string name) => o[name] is JsonValue v ? (v.TryGetValue<long>(out var i) ? i : long.Parse(v.GetValue<string>())) : null;
}
