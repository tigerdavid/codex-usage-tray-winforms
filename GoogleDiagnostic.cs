using System.Text.Json;
namespace CodexUsageTray;

// Never echo raw Google messages, metadata, identifiers or response headers.
internal static class GoogleDiagnostic
{
    static readonly Dictionary<string,string> Reasons = new() {
        ["SERVICE_DISABLED"]="API 未启用", ["accessNotConfigured"]="API 未配置",
        ["ACCESS_TOKEN_SCOPE_INSUFFICIENT"]="授权范围不足", ["insufficientPermissions"]="权限不足",
        ["IAM_PERMISSION_DENIED"]="IAM 权限不足", ["USER_PROJECT_DENIED"]="项目使用权限不足",
        ["SERVICE_USAGE_DENIED"]="服务使用权限不足", ["CONSUMER_INVALID"]="调用方项目无效",
        ["ORG_RESTRICTION_VIOLATION"]="组织策略限制", ["SECURITY_POLICY_VIOLATED"]="安全策略限制",
        ["BILLING_DISABLED"]="结算未启用", ["RATE_LIMIT_EXCEEDED"]="请求频率超限",
        ["invalid_client"]="OAuth 客户端无效", ["unauthorized_client"]="OAuth 客户端未获授权",
        ["invalid_grant"]="授权失效，请重新登录", ["invalid_scope"]="OAuth 授权范围无效",
        ["access_denied"]="授权被拒绝", ["CREDENTIALS_MISSING"]="缺少授权凭据"
    };
    static string Field(JsonElement e,string key) => e.ValueKind==JsonValueKind.Object && e.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString()! : "";
    public static GoogleError Parse(string action,int code,string body)
    {
        string reason="", status="", service="", msg="";
        try {
            using var doc=JsonDocument.Parse(body);
            var root=doc.RootElement;
            if(root.ValueKind==JsonValueKind.Object && root.TryGetProperty("error",out var err)) {
                reason=Field(root,"error"); status=Field(err,"status"); msg=Field(err,"message");
                foreach(var name in new[]{"details","errors"}) {
                    if(err.ValueKind!=JsonValueKind.Object || !err.TryGetProperty(name,out var list) || list.ValueKind!=JsonValueKind.Array) continue;
                    foreach(var item in list.EnumerateArray()) {
                        if(item.ValueKind!=JsonValueKind.Object)continue;
                        if(!Reasons.ContainsKey(reason))reason=Field(item,"reason");
                        if(item.TryGetProperty("metadata",out var meta))service=Field(meta,"service");
                    }
                }
            }
        } catch(JsonException) { }
        bool Has(string s)=>msg.Contains(s,StringComparison.OrdinalIgnoreCase);
        string label=Reasons.TryGetValue(reason,out var known)?known:
            Has("has not been used in project") && Has("disabled")?"API 未使用或已停用":
            Has("insufficient authentication scopes")?"授权范围不足":
            Has("not allowlisted") || Has("not whitelisted")?"未列入允许名单":
            Has("not available in your country")?"地区不可用":
            Has("client is not authorized") || Has("client is not allowed")?"客户端未获许可":
            Has("permission '") && Has("denied")?"缺少指定权限":
            code==403?"拒绝访问，原因未明":"请求失败，原因未明";
        string stage=action switch {"loadCodeAssist"=>"项目", "retrieveUserQuotaSummary"=>"额度", _=>"授权"};
        string report=$"{action} · HTTP {code}\r\n{label}";
        if(status is "PERMISSION_DENIED" or "UNAUTHENTICATED" or "INVALID_ARGUMENT" or "RESOURCE_EXHAUSTED" or "NOT_FOUND" or "UNAVAILABLE") report+="\r\n状态："+status;
        if(known!=null)report+="\r\n原因："+reason;
        if(service is "cloudcode-pa.googleapis.com" or "daily-cloudcode-pa.googleapis.com" or "cloudaicompanion.googleapis.com")report+="\r\n服务："+service;
        if(label.Contains("未明"))report+="\r\n未识别到明确原因，不能据此判定客户端受限。";
        return new GoogleError($"{stage} {code} · 见诊断",report);
    }
#if DEBUG
    internal static void Test(){
        foreach(var pair in Reasons){
            var body=JsonSerializer.Serialize(new {error=new {status="PERMISSION_DENIED",message="private@example.com",details=new[]{new {reason=pair.Key,metadata=new {service="cloudcode-pa.googleapis.com",consumer="private-project"}}}}});
            var r=Parse("loadCodeAssist",403,body).Report;
            if(!r.Contains(pair.Key)||!r.Contains(pair.Value)||r.Contains("private"))throw new Exception("diagnostic mapping");
        }
        foreach(var body in new[]{"<html>private</html>","null","{\"error\":{\"status\":\"private\",\"details\":[null,{\"reason\":\"private\"}]}}"}){
            var r=Parse("loadCodeAssist",403,body).Report;
            if(r.Contains("private")||!r.Contains("未明"))throw new Exception("unknown response");
        }
        if(!Parse("OAuth token",400,"{\"error\":\"invalid_grant\"}").Report.Contains("重新登录"))throw new Exception("OAuth mapping");
        Console.WriteLine($"PASS {Reasons.Count} reason mappings, privacy, malformed responses, OAuth");
    }
#endif
}
