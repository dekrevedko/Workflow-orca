using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Data.Common;
public static class StartProbe
{
    public static Action<string,string,double>? Sink;
    public static T Sync<T>(object obj,Func<T> invoke,string op,[CallerFilePath]string f="",[CallerLineNumber]int n=0)
    {
        var start=Stopwatch.GetTimestamp();
        try{return invoke();}
        finally{Record(obj,op,f,n,start);}
    }
    public static async Task<T> Run<T>(object obj, Func<Task<T>> invoke, string op, [CallerFilePath]string f="",[CallerLineNumber]int n=0)
    {
        var start=Stopwatch.GetTimestamp();
        try{return await invoke().ConfigureAwait(false);}
        finally{Record(obj,op,f,n,start);}
    }
    public static async Task Run(object obj, Func<Task> invoke,string op,[CallerFilePath]string f="",[CallerLineNumber]int n=0)
    {
        var start=Stopwatch.GetTimestamp();
        try{await invoke().ConfigureAwait(false);}
        finally{Record(obj,op,f,n,start);}
    }
    static void Record(object obj,string op,string f,int n,long start)
    {
        if(Sink is not {} sink)return;
        var took=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if(obj is DbBatch batch){
            sink($"{Path.GetFileName(f)}:{n} {op} batch",string.Join("; ",batch.BatchCommands.Select(x=>x.CommandText)),took);
            return;
        }
        var cmd=obj as DbCommand;
        var tag=cmd?.Parameters.Contains("@purpose")==true?cmd.Parameters["@purpose"].Value?.ToString():"";
        if(cmd!=null && cmd.Parameters.Contains("@changes")){
            var bytes=cmd.Parameters["@changes"].Value switch{
                string text=>text.Length*2, byte[] blob=>blob.Length, _=>-1
            };
            tag+=$" bytes={bytes}";
        }
        sink($"{Path.GetFileName(f)}:{n} {op} {tag}",cmd?.CommandText??"",took);
    }
}