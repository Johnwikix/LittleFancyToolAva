namespace FancyToolAva.Services;

/// <summary>
/// 应用正常退出前在 UI 线程调用。停止接收新工作，取消并等待已开始的操作释放资源。
/// 允许重复调用。全部参与者结束后才统一释放服务提供程序。
/// </summary>
public interface IShutdownParticipant
{
    Task StopAsync();
}
