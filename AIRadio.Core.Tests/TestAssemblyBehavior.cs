// AppLanguage.Current 为全局静态状态，多个核心测试类会临时切换语言验证中英文文案；
// 保持与 AIRadio.Desktop.Tests 一致的串行执行策略，避免并行竞态。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
