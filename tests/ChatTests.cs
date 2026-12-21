using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

static class ChatTests
{
    const string Origin = "http://127.0.0.1:8787";
    static void Check(bool ok) { if (!ok) throw new Exception("ChatGPT integration assertion failed"); }
    static async Task Reject(Func<Task> work)
    {
        try { await work(); } catch (GeneratorError) { return; }
        throw new Exception("Unexpectedly accepted request");
    }

    public static async Task Run()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var stub = new Stub();
            var ct = CancellationToken.None;
            var auth = new ChatGptSession(dir.FullName, stub);
            await Reject(()=>auth.Start("s","http://localhost:8787",null,ct));
            await Reject(()=>auth.Start("s","http://bad@127.0.0.1",null,ct));
            await Reject(()=>auth.Start("s","http://127.0.0.1.attacker.test",null,ct));
            string? host = null;
            async Task<ChatCallback> Begin(Guid? profile=null)
            {
                var start = new Uri(await auth.Start("s", Origin, profile, ct));
                Check(start.GetLeftPart(UriPartial.Path)=="https://auth.openai.com/api/accounts/authorize");
                var query = QueryHelpers.ParseQuery(start.Query);
                host ??= query["ext_agent_host_id"].ToString();
                Check(host.StartsWith("urn:uuid:") && host==query["ext_agent_host_id"].ToString());
                Check(query["redirect_uri"]==Origin+"/auth/callback" && query["code_challenge_method"]=="S256");
                Check(query["client_id"]==(profile==null ? "dynamic_agent_client" : "client1"));
                Check(query.ContainsKey("agent_name_hint")==(profile==null));
                stub.Nonce=query["nonce"].ToString();
                stub.Challenge=query["code_challenge"].ToString();
                return new ChatCallback(query["state"].ToString(),"demo",profile==null?"client1":null,null,"https://auth.openai.com");
            }
            var callback = await Begin();
            await Reject(()=>auth.Finish("wrong",Origin,callback,ct));
            await Reject(()=>auth.Finish("s",Origin,callback with { State="wrong" },ct));
            await Reject(()=>auth.Finish("s",Origin,callback with { Error="access_denied" },ct));
            await Reject(()=>auth.Finish("s",Origin,callback,ct));
            Check(stub.Exchanges==0);
            callback=await Begin();
            stub.Nonce="incorrect";
            await Reject(()=>auth.Finish("s",Origin,callback,ct));
            var profile=(await auth.Status(ct)).Profiles.Single();
            Check(!profile.Active && stub.Exchanges==1);
            var id=profile.Id;
            callback=await Begin(id);
            await Reject(()=>auth.Finish("s",Origin,callback with {ClientId="different"},ct));
            callback=await Begin(id);
            stub.Consent=false;
            var status=await auth.Finish("s",Origin,callback,ct);
            Check(status.Profiles.Single() is {Active:true,Enabled:false} && !status.Welcome);
            await Reject(()=>auth.Access(id,ct));
            stub.Consent=true;
            callback=await Begin(id);
            status=await auth.Finish("s",Origin,callback,ct);
            Check(status.Profiles.Single().Enabled && status.Welcome);
            Check(!JsonSerializer.Serialize(status).Contains("grant-secret"));
            await Reject(()=>auth.Finish("s",Origin,callback,ct));
            var path=Path.Combine(dir.FullName,"account.json");
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(path)==(UnixFileMode.UserRead|UnixFileMode.UserWrite));
            auth=new ChatGptSession(dir.FullName,stub);
            var generator=new ChatGptGenerator(auth,stub);
            var calls=await Task.WhenAll(generator.Models(id,ct), generator.Models(id,ct));
            Check(calls.All(list=>list.Single()==new TextModel("model","Demo")) && stub.Refreshes==1);
            var request=new TextRequest(id,"model","Задание",null);
            await Reject(()=>generator.Generate(request with {Prompt=" "},ct));
            await Reject(()=>generator.Generate(request with {Profile=Guid.NewGuid()},ct));
            var result=await generator.Generate(request,ct);
            Check(result=="Новый текст" && stub.Input=="Задание" && stub.Requests==1);
            stub.Truncate=true;
            await Reject(()=>generator.Generate(request with { Draft = "Черновик" },ct));
            Check(stub.Input.EndsWith("Черновик") && stub.Requests==2);
            stub.Truncate=false;
            await generator.Generate(request with {EditorialRules="Тёплый тон", Samples="Материал из стены"},ct);
            Check(stub.Instructions.Contains("Тёплый тон") && !stub.Instructions.Contains("Материал из стены"));
            Check(stub.Input.Contains("Материал из стены") && !stub.Input.Contains("Тёплый тон"));
            // An HTTP 200 may still fail after streaming has started. Never retry
            // automatically or surface the prompt, credentials or upstream messages.
            async Task Fails(string body, string expected, string media="text/event-stream",
                HttpStatusCode httpStatus=HttpStatusCode.OK, string? action=null)
            {
                var sent=stub.Requests;
                stub.Reply=new HttpResponseMessage(httpStatus) { Content=new StringContent(body,Encoding.UTF8,media) };
                stub.Reply.Headers.Add("x-request-id","req_test1");
                try { await generator.Generate(request,ct); }
                catch(GeneratorError error)
                {
                    Check(error.Diagnostic!=null && error.Diagnostic.Contains(expected) &&
                          error.Diagnostic.Contains("request_id=req_test1") && error.Diagnostic.Contains($"HTTP {(int)httpStatus}"));
                    if(action!=null) Check(error.Message.Contains(action));
                    Check(!(error.Message+error.Diagnostic).Contains("private") && stub.Requests==sent+1);
                    return;
                }
                throw new Exception("Unexpected generation success "+expected);
            }
            const string partial="data: {\"type\":\"response.output_text.delta\",\"delta\":\"private\"}\n\n";
            await Fails(partial+"data: [DONE]\n\n","stream_ended_before_completion");
            await Fails("data: {\"type\":\"response.output_text.done\",\"text\":\"private\"}\n\n","stream_ended_without_text");
            await Fails(partial+"data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\",\"message\":\"private\"}}}\n\n",
                "response.failed · subscription_sharing_usage_limit_exceeded",action:"Расход и лимиты");
            await Fails("event: response.failed\ndata: {\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_unavailable\"}}}\n\n",
                "subscription_sharing_usage_unavailable",action:"Повторите позже");
            await Fails(partial+"data: {\"type\":\"response.incomplete\",\"response\":{\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}\n\n",
                "response.incomplete · max_output_tokens",action:"Сократите");
            await Fails("data: {\"type\":\"error\",\"code\":\"invalid_request_error\",\"param\":\"input[0].content\",\"message\":\"private\"}\n\n",
                "invalid_request_error · param=input[0].content");
            await Fails("data: {\"type\":\"response.refusal.delta\",\"delta\":\"private\"}\n\n","response.refusal");
            await Fails("data: {not-valid}\n\n","invalid_json");
            await Fails("<html>private</html>","unexpected_html","text/html");
            await Fails("\r\n<!DOCTYPE html>private", "unexpected_html · content_type=text/plain · body=html", "text/plain");
            await Fails("private", "unexpected_content_type · content_type=application/octet-stream · body=unknown","application/octet-stream");
            await Fails("", "empty_body", "text/plain");
            await Fails(partial, "stream_ended_before_completion","application/octet-stream");
            await Fails("{\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"server_error\",\"message\":\"private\"}}}",
                "response.failed · server_error", "application/problem+json");
            await Fails("{\"type\":\"response.output_text.delta\",\"delta\":\"private\"}\n",
                "stream_ended_before_completion", "text/plain");
            await Fails("{\"error\":{\"code\":\"server_error\",\"message\":\"private\"}}","server_error","application/json");
            await Fails("{\"error\":{\"code\":\"subscription_sharing_unsupported_capability\",\"param\":\"model\"}}",
                "subscription_sharing_unsupported_capability · param=model","application/json",HttpStatusCode.BadRequest);
            await Fails("{\"detail\":\"private\"}","http.detail","application/json",HttpStatusCode.Forbidden);
            const string final="event: response.completed\ndata: {\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"reasoning\"},{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Весь текст\"}]}]}}\n\n";
            foreach(var prefix in new[]{"",partial})
            {
                stub.Reply=new HttpResponseMessage(HttpStatusCode.OK) {
                    Content=new StringContent(prefix+final,Encoding.UTF8,"text/event-stream") };
                Check(await generator.Generate(request,ct)=="Весь текст");
            }
            // Exercise the real generator with a non-seekable response whose first
            // event (including the UTF-8 text) arrives one byte at a time.
            const string events = "\uFEFF  : keepalive\r\n\r\n" +
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Привет\"}\r\n\r\n" +
                "event: response.completed\r\ndata: {\"response\":{\"status\":\"completed\"}}\r\n\r\n";
            foreach (var media in new string?[]{null,"text/plain","application/octet-stream","application/json","text/event-stream"})
            {
                var sent=stub.Requests;
                var content=new StreamContent(new FragmentedStream(Encoding.UTF8.GetBytes(events)));
                if(media!=null)content.Headers.ContentType=new(media);
                stub.Reply=new HttpResponseMessage(HttpStatusCode.OK){Content=content};
                Check(await generator.Generate(request,ct)=="Привет" && stub.Requests==sent+1);
            }
            const string lines = "{\"type\":\"response.output_text.delta\",\"delta\":\"Первый\"}\n" +
                "{\"type\":\"response.completed\"}\n";
            stub.Reply=new HttpResponseMessage(HttpStatusCode.OK) {
                Content=new StringContent(lines,Encoding.UTF8,"application/x-ndjson") };
            Check(await generator.Generate(request,ct)=="Первый");
            Console.WriteLine("PASS: missing or incorrect Content-Type, split SSE, JSON events, HTML and empty replies");
            Check(stub.Refreshes==1);
            Console.WriteLine("PASS: OpenAI 200 failures, incomplete responses, refusals, final text, no duplicate generation or secret echo");
            Check(await auth.Disconnect(id,ct) && stub.Revoked);
            Check(!File.ReadAllText(path).Contains("grant-secret"));
            await Reject(()=>auth.Access(id,ct));
            stub.Subject="another";
            callback=await Begin(id);
            await Reject(()=>auth.Finish("s",Origin,callback,ct));
            Check(!(await auth.Status(ct)).Profiles.Single().Active);
            Console.WriteLine("PASS: ChatGPT loopback, PKCE, nonce, identity, consent, rotation, model filtering, draft privacy, SSE and revocation");
        }
        finally { dir.Delete(true); }
    }

    sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length,1)], ct);
    }

    sealed class Stub : HttpMessageHandler, IHttpClientFactory
    {
        readonly RSA rsa=RSA.Create(2048);
        public string Nonce="", Challenge="", Subject="owner", Input="", Instructions="";
        public bool Revoked, Truncate, Consent=true;
        public int Exchanges, Refreshes, Requests;
        public HttpResponseMessage? Reply;
        public HttpClient CreateClient(string name) => new(this,false);
        static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK){Content=JsonContent.Create(data)};
        protected override void Dispose(bool disposing){if(disposing)rsa.Dispose();base.Dispose(disposing);}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            var body=req.Content==null?"":await req.Content.ReadAsStringAsync(ct);
            var form=QueryHelpers.ParseQuery(body);
            var url=req.RequestUri!.AbsoluteUri;
            if(url=="https://auth.openai.com/.well-known/jwks.json")
            {
                var key=rsa.ExportParameters(false);
                return Json(new {keys=new[]{new {kid="demo",kty="RSA",alg="RS256",use="sig",
                    n=WebEncoders.Base64UrlEncode(key.Modulus!),e=WebEncoders.Base64UrlEncode(key.Exponent!)}}});
            }
            if(url=="https://auth.openai.com/api/accounts/oauth/token")
            {
                Check(form["client_id"]=="client1" && form["resource"]=="https://api.openai.com/v1");
                if(form["grant_type"]=="refresh_token")
                {
                    Check(form["refresh_token"]=="grant-secret-1");
                    Refreshes++;
                    return Json(new {access_token="grant-secret-new",refresh_token="grant-secret-2",token_type="Bearer",expires_in=3600});
                }
                Exchanges++;
                Check(form["code"]=="demo" && form["redirect_uri"]==Origin+"/auth/callback");
                Check(Challenge==WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))));
                var jwt=new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor{
                    Claims=new Dictionary<string,object>{{"sub",Subject},{"nonce",Nonce},{"email","owner@example.org"}},
                    Issuer="https://auth.openai.com",Audience="client1",Expires=DateTime.UtcNow.AddHours(1),
                    SigningCredentials=new SigningCredentials(new RsaSecurityKey(rsa){KeyId="demo"},SecurityAlgorithms.RsaSha256)
                });
                return Json(new {access_token="grant-secret-old",refresh_token="grant-secret-1",token_type="Bearer",
                    id_token=jwt,expires_in=20,scope=Consent?"openid resource.invoke chatgpt.tokens.use.direct":"openid"});
            }
            if(url=="https://auth.openai.com/api/accounts/oauth/revoke")
            {
                Check(form["token"]=="grant-secret-2" && form["client_id"]=="client1");
                Revoked=true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            Check(req.Headers.Authorization?.ToString()=="Bearer grant-secret-new");
            if(url=="https://api.openai.com/v1/models")
                return Json(new {models=new[]{new {slug="hidden",visibility="hide",display_name="Hidden"},
                    new {slug="model",visibility="list",display_name="Demo"}}});
            Check(url=="https://api.openai.com/v1/responses" && req.Method==HttpMethod.Post);
            Check(req.Headers.Accept.Any(h=>h.MediaType=="text/event-stream") &&
                req.Content!.Headers.ContentLength==Encoding.UTF8.GetByteCount(body));
            Requests++;
            if(Reply!=null)return Reply;
            var json=JsonSerializer.Deserialize<JsonElement>(body);
            Check(!json.GetProperty("store").GetBoolean() && json.GetProperty("stream").GetBoolean());
            Check(json.GetProperty("model").GetString()=="model" && !body.Contains("grant-secret"));
            Instructions=json.GetProperty("instructions").GetString()!;
            Input=json.GetProperty("input")[0].GetProperty("content").GetString()!;
            var stream="data: {\"type\":\"response.output_text.delta\",\"delta\":\"Новый \"}\n\n"+
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"текст\"}\n\n";
            if(!Truncate)stream+="data: {\"type\":\"response.completed\"}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(stream,Encoding.UTF8,"text/event-stream")};
        }
    }
}
