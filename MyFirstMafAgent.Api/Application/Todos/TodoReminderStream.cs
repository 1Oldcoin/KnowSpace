using System.Collections.Concurrent;
using System.Threading.Channels;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 把「提醒已到点」实时推给订阅者（桌面壳的通知通道）。
///
/// <para>
/// 用内存广播而不是让壳层轮询接口：用户明确要求到点就弹，
/// 轮询短了空转、长了迟到。<see cref="Channel{T}"/> 是 BCL 自带的无锁队列，不引入新依赖。
/// </para>
///
/// <para>
/// 每个订阅者一条<b>有界</b>通道（满时丢最旧的）：订阅者卡住时宁可少弹一条，
/// 也不能让服务端内存无限增长——提醒不是审计数据，丢了不会造成不一致。
/// </para>
/// </summary>
public sealed class TodoReminderStream
{
    /// <summary>单个订阅者的积压上限。</summary>
    private const int SubscriptionCapacity = 64;

    /// <summary>当前所有订阅者。</summary>
    private readonly ConcurrentDictionary<Guid, Channel<TodoReminderNotice>> subscribers = new();

    /// <summary>把一条提醒投递给所有在线订阅者；没有订阅者时静默丢弃。</summary>
    /// <param name="notice">已由本进程抢到投递权的提醒。</param>
    public void Publish(TodoReminderNotice notice)
    {
        foreach (var channel in subscribers.Values)
            channel.Writer.TryWrite(notice);
    }

    /// <summary>订阅提醒流。释放返回对象即退订。</summary>
    /// <returns>订阅句柄。</returns>
    public Subscription Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<TodoReminderNotice>(new BoundedChannelOptions(SubscriptionCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        subscribers[id] = channel;
        return new Subscription(this, id, channel.Reader);
    }

    /// <summary>移除订阅者并结束其读取端。</summary>
    /// <param name="id">订阅 ID。</param>
    private void Unsubscribe(Guid id)
    {
        if (subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }

    /// <summary>
    /// 单个订阅。用 <c>await using</c> 保证断开时不留下悬挂的通道。
    /// </summary>
    public sealed class Subscription : IAsyncDisposable
    {
        /// <summary>所属广播器。</summary>
        private readonly TodoReminderStream owner;

        /// <summary>本订阅的 ID。</summary>
        private readonly Guid id;

        /// <summary>初始化订阅。</summary>
        /// <param name="owner">所属广播器。</param>
        /// <param name="id">订阅 ID。</param>
        /// <param name="reader">读取端。</param>
        internal Subscription(TodoReminderStream owner, Guid id, ChannelReader<TodoReminderNotice> reader)
        {
            this.owner = owner;
            this.id = id;
            Reader = reader;
        }

        /// <summary>提醒流读取端。</summary>
        public ChannelReader<TodoReminderNotice> Reader { get; }

        /// <summary>退订。</summary>
        /// <returns>完成任务。</returns>
        public ValueTask DisposeAsync()
        {
            owner.Unsubscribe(id);
            return ValueTask.CompletedTask;
        }
    }
}
