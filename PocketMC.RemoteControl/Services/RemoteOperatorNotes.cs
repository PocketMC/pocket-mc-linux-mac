using System.Text;
using Microsoft.AspNetCore.Http;
using PocketMC.Infrastructure.Services;

namespace PocketMC.RemoteControl.Services;

// Operators can edit text for their assigned server, never launchers, archives or world files.
public static class RemoteOperatorNotes
{
    private const string Folder = "PocketMCNotes";
    private const int ByteLimit = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private static bool ValidName(string name) => name.Length is >= 4 and <= 80 && name[0] != '.' &&
        (name.EndsWith(".txt",StringComparison.OrdinalIgnoreCase) || name.EndsWith(".md",StringComparison.OrdinalIgnoreCase)) &&
        name[..name.LastIndexOf('.')].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ' ');
    private static string? PathFor(string root,string? name=null)
    {
        if (name != null && !ValidName(name)) return null;
        return PathSafety.HasReparsePoint(root) ? null : PathSafety.ValidateContainedPath(root,name==null?Folder:Path.Combine(Folder,name));
    }
    public static IResult List(string root)
    {
        var path=PathFor(root);
        if (path==null) return Results.BadRequest();
        if (!Directory.Exists(path)) return Results.Ok(Array.Empty<string>());
        return Results.Ok(Directory.EnumerateFiles(path).Select(Path.GetFileName).OfType<string>()
            .Where(name=>ValidName(name) && PathFor(root,name)!=null).Order(StringComparer.OrdinalIgnoreCase).Take(100).ToArray());
    }
    public static async Task<IResult> ReadAsync(string root,string name,CancellationToken ct)
    {
        var path=PathFor(root,name);
        if(path==null) return Results.BadRequest();
        var info=new FileInfo(path);
        if(!info.Exists) return Results.NotFound();
        if(info.Length>ByteLimit) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        try
        {
            using var handle=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(handle.Length>ByteLimit) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var bytes=new byte[(int)handle.Length]; await handle.ReadExactlyAsync(bytes,ct);
            var text=Utf8.GetString(bytes);
            return RemoteTextFileContent.IsPlainText(text) ? Results.Ok(new {name, content=text}) : Results.BadRequest();
        }
        catch(DecoderFallbackException) { return Results.BadRequest(); }
    }
    public static async Task<IResult> SaveAsync(string root,string name,string? content,CancellationToken ct)
    {
        var dir=PathFor(root); var path=PathFor(root,name);
        if(dir==null || path==null || content==null || !RemoteTextFileContent.IsPlainText(content)) return Results.BadRequest();
        if(Utf8.GetByteCount(content)>ByteLimit) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        Directory.CreateDirectory(dir);
        if(!File.Exists(path) && Directory.EnumerateFileSystemEntries(dir).Take(100).Count()>=100)
            return Results.Conflict(new{error="This server already has 100 notes."});
        var temp=Path.Combine(dir,".staging-"+Guid.NewGuid().ToString("N"));
        try
        {
            var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None};
            if(!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using(var stream=new FileStream(temp,options)) await stream.WriteAsync(Utf8.GetBytes(content),ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
        return Results.Ok(new {success=true});
    }
    public static IResult Delete(string root,string name)
    {
        var path=PathFor(root,name);
        if(path==null) return Results.BadRequest();
        if(!File.Exists(path)) return Results.NotFound();
        File.Delete(path); return Results.Ok(new {success=true});
    }
}
