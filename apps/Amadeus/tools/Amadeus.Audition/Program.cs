using Amadeus.Mind;

namespace Amadeus.Audition;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (!TryParseArgs(args, out var personaDir, out var scenesPath, out var modelsPath, out var outDir, out var afterLogPath, out var seed, out var error))
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine("用法：Amadeus.Audition --persona <目录> --scenes <scenes.jsonl> --models <models.json> --out <输出目录> [--after <events.jsonl>] [--seed <整数>]");
            return 2;
        }

        try
        {
            var persona = PersonaBundle.LoadFromDirectory(personaDir);
            var scenes = AuditionFiles.LoadScenesJsonl(scenesPath);
            var models = AuditionFiles.LoadModelsJson(modelsPath);

            var runner = new AuditionRunner();
            var result = await runner.RunAsync(persona, scenes, models, outDir, afterLogPath, seed).ConfigureAwait(false);
            Console.WriteLine($"试镜完成：{result.Scenes.Count} 个场景，页面已写入 {result.HtmlPath}，对照表已写入 {result.KeyPath}。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"试镜失败：{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    internal static bool TryParseArgs(
        string[] args,
        out string personaDir,
        out string scenesPath,
        out string modelsPath,
        out string outDir,
        out string? afterLogPath,
        out int? seed,
        out string error)
    {
        personaDir = string.Empty;
        scenesPath = string.Empty;
        modelsPath = string.Empty;
        outDir = string.Empty;
        afterLogPath = null;
        seed = null;
        error = string.Empty;

        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (i + 1 >= args.Length)
            {
                error = $"参数 {flag} 缺少值。";
                return false;
            }
            var val = args[++i];
            switch (flag)
            {
                case "--persona": personaDir = val; break;
                case "--scenes": scenesPath = val; break;
                case "--models": modelsPath = val; break;
                case "--out": outDir = val; break;
                case "--after": afterLogPath = val; break;
                case "--seed":
                    if (!int.TryParse(val, out var parsedSeed))
                    {
                        error = $"--seed 必须是整数：{val}";
                        return false;
                    }
                    seed = parsedSeed;
                    break;
                default:
                    error = $"未知参数：{flag}";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(personaDir) || string.IsNullOrWhiteSpace(scenesPath) ||
            string.IsNullOrWhiteSpace(modelsPath) || string.IsNullOrWhiteSpace(outDir))
        {
            error = "必须同时提供 --persona、--scenes、--models 和 --out。";
            return false;
        }
        return true;
    }
}
