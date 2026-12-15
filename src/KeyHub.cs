// ============================================================================
// Keys.cs  --  钩子按键中转站
// KeyGuard 每收到一个真实按键就调一次 SeenVk, 供 KeyTester 判断组合是否被吞。
// 目标: .NET 2.0 + C# 3 + Win7 SP1 32 位
// ============================================================================
namespace JyRescue
{
    internal static class KeyHub
    {
        /// <summary>钩子收到按键(未注入)时回调; 为 null 表示当前不采集。</summary>
        public delegate void VkHandler(uint vk);
        public static VkHandler SeenVk;
    }
}

