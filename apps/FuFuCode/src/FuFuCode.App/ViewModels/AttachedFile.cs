using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Reading;
using FuFuCode.Imaging;

namespace FuFuCode.App.ViewModels;

/// <summary>
/// 输入框附件。识别、图片规范化与文档抽取与 FUI / FUMO 的 <c>read_file</c> 共用
/// <see cref="ImageFormats"/> / <see cref="ModelImage"/> / <see cref="DocumentExtractors"/>：
/// 桌面端、FUI 与模型自读共享同一套 20 MiB 原始图片入口 + 像素面积预算缩放压缩管线。
/// </summary>
public sealed record AttachedFile(string Path, string Context, ChatImage? Image = null)
{
    private const long MaxImageBytes = ImageDecoder.MaxInputBytes;
    private const long MaxExtractBytes = 64 * 1024 * 1024;

    public long? ByteCount { get; init; }
    public bool IsDirectory { get; init; }
    public int ReferenceNumber { get; set; }
    public string Name
    {
        get
        {
            var trimmed = System.IO.Path.TrimEndingDirectorySeparator(Path);
            var leaf = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(leaf) ? Path : leaf;
        }
    }

    public static async Task<AttachedFile> LoadAsync(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (Directory.Exists(path))
        {
            var normalized = System.IO.Path.TrimEndingDirectorySeparator(path);
            if (string.IsNullOrEmpty(normalized)) normalized = path;
            var extractedDir = DocumentExtractors.ExtractDirectory(normalized, normalized, _ => true, CancellationToken.None);
            return new(normalized, $"目录：{normalized}\n{extractedDir.Text}") { IsDirectory = true };
        }
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("文件或目录不存在", path);
        // SVG 是文本，按源码抽取；其余图片与 FUI / read_file 共用 ModelImage 像素面积预算与压缩管线。
        if (ImageFormats.MimeForPath(path) is { } mime && mime != "image/svg+xml")
        {
            if (info.Length > MaxImageBytes)
                throw new IOException($"图片超过 {MaxImageBytes / 1024 / 1024} MiB 原始输入上限");
            var data = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var sniffed = ImageFormats.Sniff(data);
            if (ImageFormats.IsNativeModelMime(mime))
            {
                if (sniffed != mime) throw new IOException("图片文件头与扩展名不符");
            }
            else if (sniffed is not null && ImageFormats.IsNativeModelMime(sniffed))
            {
                throw new IOException("图片文件头与扩展名不符");
            }

            if (!ModelImage.TryInspect(data, mime, out var width, out var height, out _, out var decoded) ||
                width <= 0 || height <= 0)
            {
                throw new IOException("图片无法解码");
            }

            var (wireBytes, wireMime) = ModelImage.PrepareModelImage(
                path, data, mime, decoded, ModelImage.MaxModelImageBytes);
            return new(path, "图片：" + path, new(System.Convert.ToBase64String(wireBytes), wireMime))
            {
                ByteCount = wireBytes.Length
            };
        }
        if (info.Length > MaxExtractBytes)
            return new(path, $"文件：{path}\n[{DocumentExtractors.FormatBytes(info.Length)} · 过大未抽取，请用 read_file 读取]") { ByteCount = info.Length };
        var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        var extracted = DocumentExtractors.ExtractFile(path, bytes, bytes.Length);
        var body = extracted.Kind == FileAttachmentKind.Text && !extracted.IsTruncated
            ? extracted.Text
            : $"[{extracted.FormatLabel} · {extracted.SummaryBadge}{(extracted.IsTruncated ? " · 已截断" : "")}]\n{extracted.Text}";
        return new(path, $"文件：{path}\n{body}") { ByteCount = info.Length };
    }
}
