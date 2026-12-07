using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TranSnowEmber;

internal sealed class DesktopBridge
{
    internal const string BrowserOrigin="chrome-extension://cfdpgoniadilbfcmlmcalkjeckjckakg/";
    internal static string Channel => "TranSnowEmber-" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(LibraryStore.DataFolder).ToUpperInvariant())))[..20];
    private const int Limit=64*1024;
    private readonly Action<Guid, string, PageContext?> dispatch;
    public DesktopBridge(Action<Guid,string,PageContext?> dispatch) => this.dispatch=dispatch;

    // Chrome native messaging and our current-user pipe both frame UTF-8 JSON with a four-byte length.
    private static async Task<byte[]?> Next(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        if(await stream.ReadAsync(header.AsMemory(0,1),token)==0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1),token);
        int length=BinaryPrimitives.ReadInt32LittleEndian(header);
        if(length is <=0 or >Limit) throw new InvalidDataException("消息过长。");
        byte[] body=new byte[length];
        await stream.ReadExactlyAsync(body,token);
        return body;
    }
    private static async Task Send(Stream stream, byte[] body,CancellationToken token)
    {
        byte[] header=new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header,body.Length);
        await stream.WriteAsync(header,token); await stream.WriteAsync(body,token); await stream.FlushAsync(token);
    }
    private static NamedPipeClientStream Client()=>new(".",Channel,PipeDirection.Out,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
    internal static async Task Activate()
    {
        using var pipe=Client();
        await pipe.ConnectAsync(2500);
        await Send(pipe,Encoding.UTF8.GetBytes("{\"type\":\"activate\"}"),default);
    }
    internal static async Task RelayBrowser()
    {
        using var input=Console.OpenStandardInput();
        var first=await Next(input,default);
        if(first==null)return;
        using var pipe=Client();
        try{await pipe.ConnectAsync(350);}
        catch(TimeoutException){
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false});
            await pipe.ConnectAsync(5500);
        }
        for(byte[]? message=first;message!=null;message=await Next(input,default))
            await Send(pipe,message,default);
    }
    public async Task Listen(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            var connection=new NamedPipeServerStream(Channel,PipeDirection.In,12,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            try{await connection.WaitForConnectionAsync(token).ConfigureAwait(false);}
            catch(OperationCanceledException){connection.Dispose();return;}
            catch{connection.Dispose();throw;}
            _=Consume(connection,token);
        }
    }
    private async Task Consume(NamedPipeServerStream pipe,CancellationToken token)
    {
        var id=Guid.NewGuid();
        try
        {
            using(pipe)
            {
                while(await Next(pipe,token).ConfigureAwait(false) is {} bytes)
                {
                    using var json=JsonDocument.Parse(bytes);
                    var obj=json.RootElement;
                    if(obj.ValueKind!=JsonValueKind.Object)continue;
                    string Get(string name,int limit) => obj.TryGetProperty(name,out var val)&&val.ValueKind==JsonValueKind.String
                        ? (val.GetString() is {} s ? s[..Math.Min(limit,s.Length)].Trim() : ""):"";
                    string type=Get("type",20);
                    if(type=="activate"||type=="clear"){dispatch(id,type,null);continue;}
                    if(type!="open"&&type!="progress")continue;
                    if(!Uri.TryCreate(Get("url",8192),UriKind.Absolute,out var uri)||uri.Scheme is not ("https" or "http")) continue;
                    int? progress=obj.TryGetProperty("progress",out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var p)?Math.Clamp(p,0,100):null;
                    string title=Get("title",400);
                    dispatch(id,type,new PageContext{Url=uri.AbsoluteUri,Title=title.Length==0?uri.Host:title,Source=uri.Host,
                        Summary=Get("summary",500),Progress=progress});
                }
            }
        }
        catch(Exception e) when(e is IOException or OperationCanceledException or JsonException or InvalidDataException) { }
        finally{if(!token.IsCancellationRequested)dispatch(id,"clear",null);}
    }
}
