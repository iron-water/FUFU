using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FuFuCode.Fufu.Im;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

const string secret = "qq-test-secret-短";
Environment.SetEnvironmentVariable("FUFU_QQ_TEST_SECRET", secret);
var tcp = new TcpListener(IPAddress.Loopback, 0); tcp.Start();
var port = ((IPEndPoint)tcp.LocalEndpoint).Port; tcp.Stop();
var prefix = $"http://127.0.0.1:{port}/qq/";
var options = new ImChannelOptions { Enabled = true, Settings = new() {
    ["appId"] = "12345", ["appSecretEnvironmentVariable"] = "FUFU_QQ_TEST_SECRET", ["webhookListenPrefix"] = prefix } };
var clock = new Clock(DateTimeOffset.UtcNow);
var handler = new FakeHandler();
using var adapter = new QqAdapter(options, new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) }, clock);
using var stop = new CancellationTokenSource();
var messages = new ConcurrentQueue<ImMessage>();
var delivered = new SemaphoreSlim(0);
var run = adapter.RunAsync((message, ct) => { messages.Enqueue(message); delivered.Release(); return Task.CompletedTask; }, stop.Token);
using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
var checks = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); checks++; Console.WriteLine("PASS " + name); }
byte[] Signature(byte[] body, string timestamp)
{
    var material = Encoding.UTF8.GetBytes(secret); var seed = new byte[32];
    for (var i=0; i<32; i++) seed[i] = material[i % material.Length];
    var signer = new Ed25519Signer(); signer.Init(true, new Ed25519PrivateKeyParameters(seed, 0));
    var prefixBytes = Encoding.UTF8.GetBytes(timestamp); signer.BlockUpdate(prefixBytes,0,prefixBytes.Length); signer.BlockUpdate(body,0,body.Length);
    return signer.GenerateSignature();
}
async Task<HttpResponseMessage> Post(string json, string? timestamp = null, bool bad = false, string app = "12345")
{
    timestamp ??= clock.GetUtcNow().ToUnixTimeSeconds().ToString(); var bytes = Encoding.UTF8.GetBytes(json);
    var signature = Signature(bytes, timestamp); if (bad) signature[0] ^= 1;
    var request = new HttpRequestMessage(HttpMethod.Post, prefix) { Content = new ByteArrayContent(bytes) };
    request.Headers.Add("X-Signature-Timestamp",timestamp); request.Headers.Add("X-Signature-Ed25519",Convert.ToHexString(signature)); request.Headers.Add("X-Bot-Appid",app);
    return await client.SendAsync(request);
}
string Event(string id, bool group = true, string outer = "event-1", string text = "hello", string? index = null) => JsonSerializer.Serialize(new
{
    op=0, id=outer, t=group ? "GROUP_AT_MESSAGE_CREATE" : "C2C_MESSAGE_CREATE",
    d=new { id, content=text, timestamp=clock.GetUtcNow().ToString("O"), group_openid="g-1",
        author=new { member_openid="member-1", user_openid="user-1", id="fallback" },
        message_scene=new { ext=index is null ? Array.Empty<string>() : new[]{"msg_idx="+index} } }
});
async Task<ImMessage> Receive() { if (!await delivered.WaitAsync(TimeSpan.FromSeconds(3))) throw new Exception("Missing callback"); messages.TryDequeue(out var m); return m!; }
try
{
    using (var r = await Post("{\n \"op\":13, \"d\":{\"plain_token\":\"hello-challenge\",\"event_ts\":\"123456\"}}"))
    {
        Check(r.StatusCode==HttpStatusCode.OK,"signed raw-body challenge accepted");
        using var j=JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Check(j.RootElement.GetProperty("plain_token").GetString()=="hello-challenge","challenge token echoed");
        Check(j.RootElement.GetProperty("signature").GetString()==Convert.ToHexString(Signature(Encoding.UTF8.GetBytes("hello-challenge"),"123456")).ToLowerInvariant(),"challenge signs event_ts + token");
    }
    using (var r=await Post(Event("reject-bad"),bad:true)) Check(r.StatusCode==HttpStatusCode.Unauthorized,"bad signature rejected");
    using (var r=await Post(Event("reject-old"),timestamp:clock.GetUtcNow().AddMinutes(-6).ToUnixTimeSeconds().ToString())) Check(r.StatusCode==HttpStatusCode.Unauthorized,"stale timestamp rejected");
    using (var r=await Post(Event("reject-app"),app:"other")) Check(r.StatusCode==HttpStatusCode.Unauthorized,"wrong app rejected");
    using (var r=await Post(Event("g-message"))) Check(await r.Content.ReadAsStringAsync()=="{\"op\":12,\"d\":0}","dispatch ACK");
    var groupMessage = await Receive();
    Check(groupMessage.Platform=="qq" && groupMessage.ConversationId=="group:g-1" && groupMessage.SenderId=="member-1" && groupMessage.MessageId=="g-message","group mapping");
    using (var r=await Post(Event("g-message",outer:"different-envelope"))) Check(r.StatusCode==HttpStatusCode.OK,"duplicate ACK");
    Check(!await delivered.WaitAsync(TimeSpan.FromMilliseconds(150)),"duplicate d.id suppressed despite envelope change");
    using (var r=await Post(Event("c-message",false))) Check(r.StatusCode==HttpStatusCode.OK,"C2C accepted");
    var direct = await Receive();
    Check(direct.ConversationId=="c2c:user-1" && direct.SenderId=="user-1","C2C mapping");
    await adapter.SendAsync(groupMessage,"reply one",CancellationToken.None);
    await adapter.SendAsync(groupMessage,"reply two",CancellationToken.None);
    await adapter.SendAsync(direct,"direct reply",CancellationToken.None);
    Check(handler.TokenCalls==1,"token cached across sends");
    var sends=handler.Sends.ToArray();
    Check(sends[0].Path=="/v2/groups/g-1/messages" && sends[2].Path=="/v2/users/user-1/messages","official group/C2C routes");
    Check(sends[0].Authorization=="QQBot token-1","QQBot authentication");
    Check(sends[0].MessageId=="g-message" && sends[0].Sequence==1 && sends[1].Sequence==2,"msg_id and incremental msg_seq");
    handler.Responses.Enqueue((HttpStatusCode.InternalServerError,"{\"code\":50055001}"));
    handler.Responses.Enqueue((HttpStatusCode.BadRequest,"{\"code\":40054005}"));
    await adapter.SendAsync(groupMessage,"ambiguous retry",CancellationToken.None);
    sends=handler.Sends.ToArray();
    Check(sends[^1].Sequence==3 && sends[^2].Sequence==3 && sends[^1].Text==sends[^2].Text,"transient retry preserves msg_seq/body; duplicate accepted");
    handler.Responses.Enqueue((HttpStatusCode.Unauthorized,"{\"code\":11244}"));
    await adapter.SendAsync(groupMessage,"refresh token",CancellationToken.None);
    Check(handler.TokenCalls==2 && handler.Sends.Last().Authorization=="QQBot token-2","401 refreshes token once");
    await adapter.SendAsync(groupMessage,"fifth reply",CancellationToken.None);
    try { await adapter.SendAsync(groupMessage,"sixth",CancellationToken.None); Check(false,"group quota"); }
    catch (InvalidOperationException) { Check(true,"group five-reply bound"); }
    clock.Advance(TimeSpan.FromMinutes(6));
    try { await adapter.SendAsync(direct,"expired",CancellationToken.None); Check(false,"expired reply"); }
    catch (InvalidOperationException) { Check(true,"expired passive reply rejected without proactive fallback"); }
    using (var r=await Post(Event("fresh"))) Check(r.StatusCode==HttpStatusCode.OK,"fresh callback after clock advance");
    var fresh=await Receive();
    await adapter.SendAsync(fresh,"refresh by expiry",CancellationToken.None);
    Check(handler.TokenCalls==3,"token refreshes before expiry");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { await adapter.SendAsync(fresh,"cancelled",cancelled.Token); Check(false,"send cancellation"); }
    catch (OperationCanceledException) { Check(true,"send cancellation propagated"); }
    using (var r=await Post("{bad-json")) Check(r.StatusCode==HttpStatusCode.BadRequest,"signed malformed JSON rejected");
    using (var r=await Post("{\"op\":\"not-an-integer\"}")) Check(r.StatusCode==HttpStatusCode.BadRequest,"wrong opcode type cannot stop transport");
    using (var r=await Post(Event("future"),timestamp:clock.GetUtcNow().AddMinutes(6).ToUnixTimeSeconds().ToString())) Check(r.StatusCode==HttpStatusCode.Unauthorized,"future timestamp rejected");
    using (var r=await client.PostAsync(prefix,new StringContent(Event("unsigned")))) Check(r.StatusCode==HttpStatusCode.Unauthorized,"missing signature rejected");
    using (var r=await client.GetAsync(prefix)) Check(r.StatusCode==HttpStatusCode.MethodNotAllowed,"non-POST rejected");
    using (var r=await Post(Event("fresh",index:"separate-index"))) Check(r.StatusCode==HttpStatusCode.OK,"optional msg_idx accepted");
    await Receive();
    Check(true,"optional message index distinguishes same d.id");
}
finally
{
    stop.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(3));
    Console.WriteLine($"Completed {checks} checks; cancellation drained listener.");
}
sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow()=>now; public void Advance(TimeSpan span)=>now+=span; }
sealed record SendRecord(string Path,string? Authorization,string MessageId,int Sequence,string Text);
sealed class FakeHandler : HttpMessageHandler
{
    public int TokenCalls;
    public ConcurrentQueue<SendRecord> Sends {get;}=new();
    public ConcurrentQueue<(HttpStatusCode Status,string Body)> Responses {get;}=new();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        if(request.RequestUri!.AbsoluteUri=="https://api.bot.qq.com/app/getAppAccessToken")
        {
            var n=Interlocked.Increment(ref TokenCalls);
            return new(HttpStatusCode.OK){Content=new StringContent($"{{\"access_token\":\"token-{n}\",\"expires_in\":\"120\"}}")};
        }
        using var j=JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct)); var d=j.RootElement;
        Sends.Enqueue(new(request.RequestUri.AbsolutePath,request.Headers.Authorization?.ToString(),d.GetProperty("msg_id").GetString()!,d.GetProperty("msg_seq").GetInt32(),d.GetProperty("content").GetString()!));
        if(Responses.TryDequeue(out var response)) return new(response.Status){Content=new StringContent(response.Body)};
        return new(HttpStatusCode.OK){Content=new StringContent("{\"id\":\"sent\"}")};
    }
}
