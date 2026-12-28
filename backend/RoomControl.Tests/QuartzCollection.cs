using Xunit;

namespace RoomControl.Api.Tests;

/// <summary>启动 Quartz 调度器的测试共享同一宿主，并禁止与其他集合并行运行。</summary>
/// <summary>表示Quartz Collection相关的数据和职责。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class QuartzCollection : ICollectionFixture<QuartzSchedulerFixture>
{
    /// <summary>编译时常量；初始化值为 "Quartz"。</summary>
    public const string Name = "Quartz";
}
