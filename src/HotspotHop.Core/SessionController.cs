using System.Text.Json;

namespace HotspotHop.Core;

public record Target(string Mode, string AdapterId);
public record HopValues(int IPv4, int IPv6);
public record SessionContext(string Machine, string User, string Boot);
public sealed class SessionRecord
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public SessionContext Context { get; set; } = new("", "", "");
    public Target Target { get; set; } = new("", "");
    public HopValues Original { get; set; } = new(0, 0);
    public string NetworkKey { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    // Write-ahead intent: persisted BEFORE each OS write, including writes that time out.
    public bool IPv4Pending { get; set; }
    public bool IPv6Pending { get; set; }
}
public interface IHopBackend
{
    Task<HopValues> ReadAsync(Target target);
    async Task<int> ReadFamilyAsync(Target target, int family)
    {
        var values = await ReadAsync(target);
        return family == 4 ? values.IPv4 : values.IPv6;
    }
    Task WriteAsync(Target target, int family, int value);
}
public interface ISessionStore
{
    SessionRecord? Load();
    void Save(SessionRecord record);
    void Clear();
    void Archive();
}
public sealed class FileSessionStore(string directory) : ISessionStore
{
    public string JournalPath => Path.Combine(directory, "session.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    public SessionRecord? Load()
    {
        if (!File.Exists(JournalPath)) return null;
        if (new FileInfo(JournalPath).Length > 32768) throw new InvalidDataException("Слишком большой журнал. Применение запрещено.");
        return JsonSerializer.Deserialize<SessionRecord>(File.ReadAllText(JournalPath))
            ?? throw new InvalidDataException("Пустой журнал. Применение запрещено.");
    }
    public void Save(SessionRecord record)
    {
        Directory.CreateDirectory(directory);
        string temporary = JournalPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, record, Options);
            stream.Flush(true);
        }
        File.Move(temporary, JournalPath, true);
    }
    public void Clear() => File.Delete(JournalPath);
    public void Archive() => File.Move(JournalPath, Path.Combine(directory, $"previous-boot-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json"));
}
// All calls are serialized by the UI. No automatic reapplication after network changes.
public sealed class SessionController(IHopBackend backend, ISessionStore store, SessionContext context)
{
    public SessionRecord? Session { get; private set; }
    public SessionRecord? LastSnapshot { get; private set; }
    public bool HasSession => Session is not null;
    public void BindNetwork(string networkKey)
    {
        if (Session is null || Session.Context != context) throw new InvalidOperationException("Нет текущей сессии.");
        Session.NetworkKey = networkKey;
        store.Save(Session);
    }
    public async Task<string> RecoverAsync()
    {
        Session = store.Load();
        if (Session is null) return "Готово к работе";
        Validate(Session);
        if (Session.Context.Machine != context.Machine || Session.Context.User != context.User)
            throw new InvalidOperationException("Журнал принадлежит другому компьютеру или пользователю. Автовосстановление запрещено.");
        if (Session.Context.Boot != context.Boot)
        {
            // ActiveStore is reset by a reboot. Never replay a stale snapshot into a new boot.
            store.Archive();
            Session = null;
            return "Журнал прошлой загрузки сохранён в архив. Старые значения не применялись.";
        }
        LastSnapshot = Session;
        await RestoreAsync();
        return "Незавершённая сессия восстановлена";
    }
    public async Task ActivateAsync(Target target, string networkKey)
    {
        if (Session is not null || store.Load() is not null) throw new InvalidOperationException("Сначала восстановите предыдущую сессию.");
        var original = await backend.ReadAsync(target);
        var record = new SessionRecord { Context = context, Target = target, Original = original, NetworkKey = networkKey };
        Validate(record);
        store.Save(record); // No OS modification until a durable snapshot exists.
        Session = record;
        LastSnapshot = record;
        try
        {
            if (original.IPv4 != 65)
            {
                record.IPv4Pending = true; store.Save(record);
                await backend.WriteAsync(target, 4, 65);
                if ((await backend.ReadAsync(target)).IPv4 != 65) throw new IOException("IPv4: Windows не подтвердила значение 65.");
            }
            if (original.IPv6 != 65)
            {
                record.IPv6Pending = true; store.Save(record);
                await backend.WriteAsync(target, 6, 65);
            }
            if (await backend.ReadAsync(target) != new HopValues(65, 65)) throw new IOException("Проверка применённых значений не пройдена.");
        }
        catch (Exception applyError)
        {
            try { await RestoreAsync(); }
            catch (Exception restoreError) { throw new AggregateException("Применение не завершено. Откат требует повторного восстановления; журнал сохранён.", applyError, restoreError); }
            throw new InvalidOperationException("Применение не завершено; исходные значения возвращены. " + applyError.Message, applyError);
        }
    }
    public async Task RestoreAsync()
    {
        if (Session is null) return;
        Validate(Session);
        if (Session.Context != context) throw new InvalidOperationException("Контекст сессии изменился; восстановление запрещено.");
        List<string> errors = [];
        // Independent attempts: failure for one family must not prevent restoring the other.
        foreach (int family in new[] { 6, 4 })
        {
            bool pending = family == 4 ? Session.IPv4Pending : Session.IPv6Pending;
            if (!pending) continue;
            try
            {
                int current = await backend.ReadFamilyAsync(Session.Target, family);
                int original = family == 4 ? Session.Original.IPv4 : Session.Original.IPv6;
                // Compare-before-restore avoids overwriting a third-party change.
                if (current != original)
                {
                    if (current != 65) throw new InvalidOperationException($"IPv{family}: значение {current} изменено извне. Ожидалось 65 или {original}; автоматическая запись запрещена.");
                    await backend.WriteAsync(Session.Target, family, original);
                    int verified = await backend.ReadFamilyAsync(Session.Target, family);
                    if (verified != original) throw new IOException($"IPv{family}: восстановление не подтверждено.");
                }
                if (family == 4) Session.IPv4Pending = false; else Session.IPv6Pending = false;
                store.Save(Session);
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        if (errors.Count != 0) throw new IOException(string.Join(Environment.NewLine, errors));
        store.Clear();
        Session = null;
    }
    private static void Validate(SessionRecord s)
    {
        if (s.Version != 1 || s.Id == Guid.Empty || s.Context is null || s.Target is null || s.Original is null ||
            string.IsNullOrWhiteSpace(s.Context.Boot) || string.IsNullOrWhiteSpace(s.Context.User) ||
            string.IsNullOrWhiteSpace(s.Context.Machine) || s.Target.Mode is not ("interface" or "global") ||
            !Guid.TryParse(s.Target.AdapterId, out _) || s.Original.IPv4 is < 0 or > 255 || s.Original.IPv6 is < 0 or > 255 ||
            (s.Target.Mode == "global" && (s.Original.IPv4 == 0 || s.Original.IPv6 == 0)))
            throw new InvalidDataException("Неверный формат журнала или исходных значений. Изменения заблокированы.");
    }
}
