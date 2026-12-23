using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;
sealed class Wire:IObserver<DiagnosticListener>,IObserver<KeyValuePair<string,object?>>,IDisposable
{
    readonly List<IDisposable> subs=new();
    int commands;
    readonly List<Dictionary<string,long>> data=new();
    int npgsql;
    internal Wire(){
        subs.Add(DiagnosticListener.AllListeners.Subscribe(this));
        var listener=new ActivityListener {
            ShouldListenTo=s=>s.Name=="Npgsql",
            Sample=(ref ActivityCreationOptions<ActivityContext> options)=>ActivitySamplingResult.AllData,
            ActivityStarted=a=>{if(StartProbe.Sink!=null)Interlocked.Increment(ref npgsql);}
        };
        ActivitySource.AddActivityListener(listener);subs.Add(listener);
    }
    public void OnNext(DiagnosticListener listener){
        if(listener.Name=="SqlClientDiagnosticListener")
            subs.Add(listener.Subscribe(this,n=>n==SqlClientConnectionOpenAfter.Name || n==SqlClientConnectionCloseBefore.Name || n==SqlClientCommandBefore.Name));
    }
    public void OnNext(KeyValuePair<string,object?> e){
        if(StartProbe.Sink is null)return;
        if(e.Value is SqlClientConnectionOpenAfter a){
            a.Connection.StatisticsEnabled=true;
            a.Connection.ResetStatistics();
        }
        if(e.Value is SqlClientCommandBefore)Interlocked.Increment(ref commands);
        if(e.Value is SqlClientConnectionCloseBefore b && b.Connection.StatisticsEnabled && b.Connection.State==System.Data.ConnectionState.Open){
            var stats=b.Connection.RetrieveStatistics();
            lock(data)data.Add(new[]{"ServerRoundtrips","BytesSent","BytesReceived","BuffersSent","BuffersReceived","Transactions"}.ToDictionary(key=>key,key=>Convert.ToInt64(stats[key])));
        }
    }
    public void Reset(){data.Clear();commands=0;npgsql=0;}
    public object Read()=> new {commands,npgsql,connections=data.Count,total=data.SelectMany(r=>r).GroupBy(x=>x.Key).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Value))};
    public void OnCompleted(){}
    public void OnError(Exception error){}
    public void Dispose(){foreach(var s in subs)s.Dispose();}
}
