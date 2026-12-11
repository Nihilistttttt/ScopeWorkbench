using System.Text.Encodings.Web;
using System.Text.Json;

namespace ScopeWorkbench.Services;

/// <summary>
/// 所有本地 JSON 文件（settings / presets / measure-presets / ui-settings）共用的序列化选项。
/// 默认编码器会把中文转成 \u65B9\u6848 这种转义，人工看配置文件很难读；这里用宽松编码直出中文。
/// </summary>
public static class StorageJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
