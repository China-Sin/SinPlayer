using Xunit;

// 被测目标（AppConfig / ResumeStore / Dbg）持有进程级静态状态，
// 并行跑测试类会让「屏蔽词钳制」与「LRU 淘汰」互相污染，这里全局关闭并行。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
