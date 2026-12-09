using System.Collections.Concurrent;

namespace CurrentLyrics.Services;

/// <summary>
/// 「这个源这首歌唱过了、没有」的短期记忆。
///
/// 以前它是**永久**的（进程内一个字典，重启才清）：一次网络抖动导致四家全 404，这首歌就整场
/// 会话再也不会被问第二次 —— 属于典型的"有正确源却没被采用"。现在给一条短时效：过 10 分钟
/// 自动重新给机会，代价只有一次请求。
///
/// 注意只在**确定没有**时才写（HTTP 404 / 解析失败 / 候选全被否决）。超时和断网不写 ——
/// 那是我们没问到，不能算源里没有。
/// </summary>
internal static class NegativeCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<long, DateTime> Entries = new();

    public static bool Has(long id) =>
        Entries.TryGetValue(id, out var at) && DateTime.UtcNow - at < Ttl;

    public static void Add(long id) => Entries[id] = DateTime.UtcNow;

    public static void Forget(long id) => Entries.TryRemove(id, out _);
}
