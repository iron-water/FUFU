using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Fumo.Protocols;

/// <summary>
/// 手机对等线协议 <c>fufucode.mobile.v1</c> 的共用字面值：版本名、RPC 名与白名单。
/// 桌面中继（BrowserRelay 的 <c>MobileRelayConnection</c> / <c>BrowserRelayServer.Mobile</c>）与手机客户端
/// （<c>Jiii.Core.Remote.MobileRelayClient</c> / <c>PhoneSessionPeer</c>）读同一份，避免两边各写一套字面值后悄悄漂移。
/// 只收录两边已经实际共用的内容；新增方法或放宽白名单属于协议与权限变更，不在这里顺手做。
/// </summary>
public static class MobilePeerWire
{
    /// <summary>WebSocket 子协议名：升级请求头、协商结果与桥接能力通告都必须逐字一致。</summary>
    public const string Protocol = "fufucode.mobile.v1";

    /// <summary>协议主版本：双方必须完全一致，不等即拒绝握手。</summary>
    public const int Major = 1;

    /// <summary>当前次版本：同主版本内只要求 <c>minor &gt;= 0</c>（接受对端更高次版本），握手应答回填此值。</summary>
    public const int Minor = 0;

    /// <summary>RPC 方法名（含握手方法，以及只在反向白名单里的 <see cref="ToolInvoke"/>）。</summary>
    public static class Methods
    {
        public const string Hello = "hello";
        public const string HostOverview = "host.overview";
        public const string WorkspaceList = "workspace.list";
        public const string SessionSnapshot = "session.snapshot";
        public const string SessionSubscribe = "session.subscribe";
        public const string SessionUnsubscribe = "session.unsubscribe";
        public const string SessionSend = "session.send";
        public const string SessionStop = "session.stop";
        public const string SessionRespond = "session.respond";
        public const string SessionEvents = "session.events";
        public const string SessionAsset = "session.asset";
        public const string ToolInvoke = "tool.invoke";
    }

    /// <summary>配对作用域名（桌面设备账本校验与手机端凭据交集都用这些字面值）。</summary>
    public static class Scopes
    {
        public const string Read = "read";
        public const string Control = "control";
        public const string Approve = "approve";
        public const string Export = "export";
        public const string Teams = "teams";
    }

    /// <summary>
    /// 正向 RPC 白名单：方法 → 配对时必须授予的作用域。
    /// 桌面据此协商能力并对每次调用鉴权，手机据此过滤宿主回报的能力；不在表内的方法一律不可用。
    /// </summary>
    public static readonly FrozenDictionary<string, string> RequiredScope =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Methods.HostOverview] = Scopes.Read,
            [Methods.WorkspaceList] = Scopes.Read,
            [Methods.SessionSnapshot] = Scopes.Read,
            [Methods.SessionSubscribe] = Scopes.Read,
            [Methods.SessionUnsubscribe] = Scopes.Read,
            [Methods.SessionSend] = Scopes.Control,
            [Methods.SessionStop] = Scopes.Control,
            [Methods.SessionRespond] = Scopes.Approve,
            [Methods.SessionEvents] = Scopes.Export,
            [Methods.SessionAsset] = Scopes.Export,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// 反向（桌面调手机）方法白名单：手机只把表内方法授予已配对桌面，桌面协商时也只保留表内方法。
    /// 正向配对作用域不能授予这些入口；不在表内的方法按未协商 / 不支持处理。
    /// </summary>
    public static readonly FrozenSet<string> PeerMethods =
        new HashSet<string>(StringComparer.Ordinal)
        {
            Methods.HostOverview, Methods.WorkspaceList, Methods.SessionSnapshot,
            Methods.SessionSend, Methods.SessionStop, Methods.SessionEvents, Methods.SessionAsset,
            Methods.ToolInvoke,
        }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>配对允许出现的作用域名白名单（与桌面设备账本一致；白名单本身不授予任何权限）。</summary>
    public static readonly FrozenSet<string> AllowedScopes =
        new HashSet<string>(StringComparer.Ordinal)
        {
            Scopes.Read, Scopes.Control, Scopes.Approve, Scopes.Export, Scopes.Teams,
        }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>是否在反向方法白名单内，与 <see cref="PeerMethods"/> 同一集合；null 一律为 false。</summary>
    public static bool IsPeerMethod(string method) => method is not null && PeerMethods.Contains(method);
}
