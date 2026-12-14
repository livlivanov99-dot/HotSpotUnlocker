using HotspotHop.Core;
using System.Text.Json;

var context = new SessionContext("machine", "user", "boot-1");
var target = new Target("interface", "d01d7348-398c-4084-8dc2-1264f75b7d43");
int passed = 0;
async Task Test(string name, Func<Task> test)
{
    await test(); Console.WriteLine("PASS " + name); passed++;
}
void Equal(object expected, object? actual)
{ if (!Equals(expected, actual)) throw new Exception($"Expected {expected}; actual {actual}"); }
async Task Fails(Func<Task> action)
{ try { await action(); } catch { return; } throw new Exception("Expected failure"); }
await Test("Distinct originals and inheritance zero survive a full cycle", async () =>
{
    var backend = new FakeBackend(new(0, 77)); var store = new MemoryStore();
    var engine = new SessionController(backend, store, context);
    await engine.ActivateAsync(target, "profile"); Equal(new HopValues(65,65), backend.Values);
    Equal(new HopValues(0,77), store.Record!.Original);
    await engine.RestoreAsync(); Equal(new HopValues(0,77), backend.Values); Equal(false, engine.HasSession);
});
await Test("Already 65: no redundant writes or restore", async () =>
{
    var backend = new FakeBackend(new(65,65)); var engine = new SessionController(backend, new MemoryStore(), context);
    await engine.ActivateAsync(target, "p"); await engine.RestoreAsync(); Equal(0,backend.Writes);
});
await Test("IPv6 apply failure rolls back IPv4", async () =>
{
    var backend = new FakeBackend(new(128,64)) { FailSixApply=true }; var store = new MemoryStore();
    var engine = new SessionController(backend,store,context);
    await Fails(()=>engine.ActivateAsync(target,"p")); Equal(new HopValues(128,64),backend.Values); Equal(false,engine.HasSession);
});
await Test("Write then timeout still rolls back using durable intent", async () =>
{
    var backend = new FakeBackend(new(101,102)) { ThrowAfterWrite=true }; var store=new MemoryStore();
    backend.BeforeWrite = family => Equal(true, family==4 ? store.Record!.IPv4Pending : store.Record!.IPv6Pending);
    var engine=new SessionController(backend,store,context);
    await Fails(()=>engine.ActivateAsync(target,"p")); Equal(new HopValues(101,102),backend.Values); Equal(false,engine.HasSession);
});
await Test("Unconfirmed apply readback causes rollback", async () =>
{
    var backend=new FakeBackend(new(90,91)){IgnoreApply=true}; var engine=new SessionController(backend,new MemoryStore(),context);
    await Fails(()=>engine.ActivateAsync(target,"p")); Equal(new HopValues(90,91),backend.Values);
});
await Test("Failed snapshot write prevents all OS writes", async () =>
{
    var backend=new FakeBackend(new(128,128)); var engine=new SessionController(backend,new MemoryStore{FailSave=true},context);
    await Fails(()=>engine.ActivateAsync(target,"p")); Equal(0,backend.Writes);
});
await Test("Failed rollback keeps journal and still restores other family", async () =>
{
    var backend=new FakeBackend(new(128,64)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
    await engine.ActivateAsync(target,"p"); backend.FailSixRestore=true;
    await Fails(()=>engine.RestoreAsync()); Equal(new HopValues(128,65),backend.Values); Equal(true,store.Record!.IPv6Pending); Equal(false,store.Record.IPv4Pending);
    backend.FailSixRestore=false; await engine.RestoreAsync(); Equal(new HopValues(128,64),backend.Values);
});
await Test("Crash recovery on same boot restores both originals", async () =>
{
    var backend=new FakeBackend(new(63,129)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
    await engine.ActivateAsync(target,"p"); var restarted=new SessionController(backend,store,context);
    await restarted.RecoverAsync(); Equal(new HopValues(63,129),backend.Values); Equal(false,restarted.HasSession);
});
await Test("New boot archives without replaying stale values", async () =>
{
    var backend=new FakeBackend(new(128,128)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
    await engine.ActivateAsync(target,"p"); backend.Values=new(64,64); int writes=backend.Writes;
    await new SessionController(backend,store,context with {Boot="boot-2"}).RecoverAsync();
    Equal(writes,backend.Writes); Equal(true,store.Archived); Equal(new HopValues(64,64),backend.Values);
});
await Test("Wrong user or machine cannot replay a journal", async () =>
{
    foreach(var wrong in new[]{context with {User="other"},context with {Machine="other"}})
    {
        var backend=new FakeBackend(new(90,90)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
        await engine.ActivateAsync(target,"p"); int writes=backend.Writes;
        await Fails(()=>new SessionController(backend,store,wrong).RecoverAsync()); Equal(writes,backend.Writes);
    }
});
await Test("External change is preserved while other family restores", async () =>
{
    var backend=new FakeBackend(new(128,129)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
    await engine.ActivateAsync(target,"p"); backend.Values=new(66,65);
    await Fails(()=>engine.RestoreAsync()); Equal(new HopValues(66,129),backend.Values); Equal(true,engine.HasSession);
});
await Test("Write-ahead crash before first write is idempotent", async () =>
{
    var backend=new FakeBackend(new(128,64)); var store=new MemoryStore{Record=new SessionRecord {Context=context,Target=target,Original=new(128,64),IPv4Pending=true}};
    await new SessionController(backend,store,context).RecoverAsync(); Equal(0,backend.Writes); Equal(null!,store.Record);
});
await Test("Tampered journal range/mode is rejected", async () =>
{
    foreach(var record in new[]{new SessionRecord{Context=context,Target=target,Original=new(-1,64)},new SessionRecord{Context=context,Target=target with {Mode="shell"},Original=new(128,128)}})
    {
        var backend=new FakeBackend(new(65,65)); var store=new MemoryStore{Record=record};
        await Fails(()=>new SessionController(backend,store,context).RecoverAsync()); Equal(0,backend.Writes);
    }
});
await Test("Global mode uses separate snapshots", async () =>
{
    var backend=new FakeBackend(new(127,128)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
    await engine.ActivateAsync(target with {Mode="global"},"p"); await engine.RestoreAsync(); Equal(new HopValues(127,128),backend.Values);
});
await Test("Disk journal roundtrip, replacement, archive and malformed input", async () =>
{
    string path=Path.Combine(Path.GetTempPath(),"HotspotHop-tests-"+Guid.NewGuid());
    try
    {
        var store=new FileSessionStore(path); var record=new SessionRecord{Context=context,Target=target,Original=new(0,80)};
        store.Save(record); Equal(record.Original,store.Load()!.Original); record.IPv4Pending=true; store.Save(record); Equal(true,store.Load()!.IPv4Pending);
        store.Archive(); Equal(null!,store.Load()); store.Save(record); store.Clear(); Equal(null!,store.Load());
        File.WriteAllText(store.JournalPath,"{ broken"); await Fails(()=>Task.Run(()=>store.Load()));
    }
    finally { foreach(string file in Directory.GetFiles(path)) File.Delete(file); Directory.Delete(path); }
});
await Test("Global pre-arm without a connected network preserves originals and binds later", async () =>
{
    var backend=new FakeBackend(new(128,64)); var store=new MemoryStore(); var engine=new SessionController(backend,store,context);
    await engine.ActivateAsync(target with {Mode="global"},"WAITING_FOR_WIFI_V1");
    Equal(new HopValues(65,65),backend.Values);
    int writes=backend.Writes; engine.BindNetwork("connected-hotspot");
    Equal(writes,backend.Writes); Equal("connected-hotspot",store.Record!.NetworkKey);
    await engine.RestoreAsync(); Equal(new HopValues(128,64),backend.Values);
});
await Test("Kill switch confirms disconnect before restore", async () =>
{
    var events=new List<string>();
    await SafetyStop.ExecuteAsync(()=>{events.Add("disconnect");return Task.CompletedTask;},()=>{events.Add("restore");return Task.CompletedTask;});
    Equal("disconnect,restore",string.Join(',',events));
});
await Test("Kill switch disconnect failure prevents unsafe restore", async () =>
{
    bool restored=false;
    await Fails(()=>SafetyStop.ExecuteAsync(()=>throw new IOException("disconnect failed"),()=>{restored=true;return Task.CompletedTask;}));
    Equal(false,restored);
});
await Test("Kill switch retry can finish after a failed disconnect", async () =>
{
    bool failed=true; int restores=0;
    Task Disconnect(){if(failed)throw new IOException("pending");return Task.CompletedTask;}
    Task Restore(){restores++;return Task.CompletedTask;}
    await Fails(()=>SafetyStop.ExecuteAsync(Disconnect,Restore)); Equal(0,restores);
    failed=false;await SafetyStop.ExecuteAsync(Disconnect,Restore); Equal(1,restores);
});
Console.WriteLine($"{passed} tests passed. No Windows network settings were changed.");

sealed class MemoryStore : ISessionStore
{
    public SessionRecord? Record; public bool FailSave,Archived;
    public SessionRecord? Load()=>Record is null ? null : JsonSerializer.Deserialize<SessionRecord>(JsonSerializer.Serialize(Record));
    public void Save(SessionRecord record) { if(FailSave)throw new IOException("disk full"); Record=JsonSerializer.Deserialize<SessionRecord>(JsonSerializer.Serialize(record)); }
    public void Clear()=>Record=null;
    public void Archive(){Archived=true;Record=null;}
}
sealed class FakeBackend(HopValues original) : IHopBackend
{
    public HopValues Values=original;
    public bool FailSixApply,ThrowAfterWrite,IgnoreApply,FailSixRestore;
    public int Writes;
    public Action<int>? BeforeWrite;
    public Task<HopValues> ReadAsync(Target target)=>Task.FromResult(Values);
    public Task WriteAsync(Target target,int family,int value)
    {
        BeforeWrite?.Invoke(family); Writes++;
        if(family==6 && (value==65 && FailSixApply || value!=65 && FailSixRestore))throw new IOException("simulated write failure");
        if(IgnoreApply&&value==65)return Task.CompletedTask;
        Values=family==4?Values with {IPv4=value}:Values with {IPv6=value};
        if(ThrowAfterWrite&&value==65){ThrowAfterWrite=false;throw new TimeoutException("timeout after write");}
        return Task.CompletedTask;
    }
}
