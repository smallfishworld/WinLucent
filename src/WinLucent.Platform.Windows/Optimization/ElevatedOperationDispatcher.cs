using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinLucent.Core.Optimization;

namespace WinLucent.Platform.Windows.Optimization;

public enum ElevatedOperationKind
{
    ServiceSetStartMode,
    ScheduledTaskToggle,
    HibernateToggle
}

public sealed record ElevatedOperationRequest(
    ElevatedOperationKind Kind,
    string? TargetName = null,
    ServiceStartModeKind TargetServiceMode = ServiceStartModeKind.Manual,
    bool TargetEnabled = false);

public sealed record ElevatedOperationResponse(
    bool Succeeded,
    string Message,
    ServiceStartModeKind PreviousServiceMode = ServiceStartModeKind.Unknown,
    ServiceStartModeKind AppliedServiceMode = ServiceStartModeKind.Unknown);

/// <summary>
/// 按需单次 UAC 受控执行器：主 GUI 始终保持标准用户权限，仅在用户确认系统级修改时临时拉起短生命周期提权子进程，执行完毕立即退出。
/// </summary>
public static class ElevatedOperationDispatcher
{
    public const string CliFlag = "--elevated-op";
    private const int Win32ErrorCancelled = 1223;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<(ElevatedOperationResponse Response, bool UserCancelledUac)> RunElevatedAsync(
        ElevatedOperationRequest request,
        CancellationToken cancellationToken = default)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return (new ElevatedOperationResponse(false, "无法定位主程序路径，无法发起按需提权。"), false);
        }

        var tempDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinLucent",
            "elevated");
        Directory.CreateDirectory(tempDir);

        var opId = Guid.NewGuid().ToString("N");
        var reqFile = Path.Combine(tempDir, $"req-{opId}.json");
        var resFile = Path.Combine(tempDir, $"res-{opId}.json");

        try
        {
            await File.WriteAllTextAsync(reqFile, JsonSerializer.Serialize(request, JsonOptions), cancellationToken).ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{CliFlag} \"{reqFile}\" \"{resFile}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process? child;
            try
            {
                child = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == Win32ErrorCancelled)
            {
                return (new ElevatedOperationResponse(false, "您已取消管理员授权，未对系统进行任何修改。"), true);
            }

            if (child is null)
            {
                return (new ElevatedOperationResponse(false, "未能启动按需提权子进程。"), false);
            }

            using (child)
            {
                await child.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (File.Exists(resFile))
            {
                var json = await File.ReadAllTextAsync(resFile, cancellationToken).ConfigureAwait(false);
                var resp = JsonSerializer.Deserialize<ElevatedOperationResponse>(json, JsonOptions);
                if (resp is not null)
                {
                    return (resp, false);
                }
            }

            return (new ElevatedOperationResponse(false, "提权子进程未返回执行结果。"), false);
        }
        finally
        {
            try { if (File.Exists(reqFile)) File.Delete(reqFile); } catch { }
            try { if (File.Exists(resFile)) File.Delete(resFile); } catch { }
        }
    }

    /// <summary>
    /// 在提权子进程中执行单次受控操作并写回结果文件（内置纵深安全校验）。
    /// </summary>
    public static int ExecuteElevatedEntrypoint(string requestFilePath, string resultFilePath)
    {
        ElevatedOperationResponse response;
        try
        {
            if (!File.Exists(requestFilePath))
            {
                response = new ElevatedOperationResponse(false, "未找到提权操作请求文件。");
            }
            else
            {
                var req = JsonSerializer.Deserialize<ElevatedOperationRequest>(File.ReadAllText(requestFilePath), JsonOptions);
                response = req is null
                    ? new ElevatedOperationResponse(false, "提权请求格式无效。")
                    : DispatchValidated(req);
            }
        }
        catch (Exception ex)
        {
            response = new ElevatedOperationResponse(false, $"提权执行异常：{ex.Message}");
        }

        try
        {
            File.WriteAllText(resultFilePath, JsonSerializer.Serialize(response, JsonOptions));
        }
        catch
        {
            // ignore write error
        }

        return response.Succeeded ? 0 : 1;
    }

    private static ElevatedOperationResponse DispatchValidated(ElevatedOperationRequest req) => req.Kind switch
    {
        ElevatedOperationKind.ServiceSetStartMode =>
            WindowsServiceManager.ApplyStartModeElevated(req.TargetName ?? string.Empty, req.TargetServiceMode),
        ElevatedOperationKind.ScheduledTaskToggle =>
            WindowsScheduledTaskManager.ApplyTaskToggleElevated(req.TargetName ?? string.Empty, req.TargetEnabled),
        ElevatedOperationKind.HibernateToggle =>
            WindowsSystemOptimizer.ApplyHibernateElevated(req.TargetEnabled),
        _ => new ElevatedOperationResponse(false, $"不支持的提权操作类型：{req.Kind}")
    };
}
