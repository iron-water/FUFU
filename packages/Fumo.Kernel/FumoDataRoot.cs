namespace Fumo.Kernel;

/// <summary>
/// 数据根路径解析器：宿主可在启动时调用 <see cref="Configure"/> 注入产品名与环境变量名；
/// 未显式配置时沿用 FuFuCode 兼容默认（<c>FUFUCODE_DATA_ROOT</c> → <c>%LOCALAPPDATA%\FuFuCode</c>）。
/// </summary>
public static class FumoDataRoot
{
    public const string EnvironmentVariable = "FUFUCODE_DATA_ROOT";

    private static volatile string _environmentVariable = EnvironmentVariable;
    private static volatile string _productDirectoryName = "FuFuCode";

    public static void Configure(string environmentVariable, string productDirectoryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(productDirectoryName);
        _environmentVariable = environmentVariable.Trim();
        _productDirectoryName = productDirectoryName.Trim();
    }

    public static string Default()
    {
        var envVar = _environmentVariable;
        var productName = _productDirectoryName;
        var overridden = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;

        if (!OperatingSystem.IsWindows())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return Path.Combine(xdg, productName);
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
            return Path.Combine(local, productName);

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(home, ".local", "share", productName);

        throw new InvalidOperationException(
            $"无法确定 {productName} 数据根目录：请设置 {envVar} 或 HOME / XDG_DATA_HOME。");
    }
}
