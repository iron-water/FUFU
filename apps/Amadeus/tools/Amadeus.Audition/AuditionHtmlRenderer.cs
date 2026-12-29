using System.Net;
using System.Text;
using System.Text.Json;

namespace Amadeus.Audition;

/// <summary>
/// 生成严格盲测的独立 HTML 评审页：
/// - 源码中绝不出现任何模型名、模型 ID 或来源标签（“刚醒来”/“长聊之后”/fresh/after）；
/// - 每题单选 + 备注，做完后汇总每个不透明盲测组被选中次数；
/// - 可在完成后由评审人手动选择同目录的 key.json 揭晓真名。
/// </summary>
public static class AuditionHtmlRenderer
{
    public static string Render(IReadOnlyList<BlindSceneView> scenes, IReadOnlyList<string> blindGroupIds)
    {
        var payloadJson = JsonSerializer.Serialize(new
        {
            groups = blindGroupIds,
            scenes = scenes.Select(s => new
            {
                id = s.SceneId,
                context = s.Context,
                heard = s.Heard,
                options = s.Options.Select(o => new
                {
                    optionId = o.OptionId,
                    groupId = o.BlindGroupId,
                    label = o.Label,
                    spoken = o.SpokenText,
                    inner = o.InnerThought,
                    failed = o.Failed,
                }),
            }),
        });
        // 防 </script> 注入
        var safeJson = payloadJson.Replace("</", "<\\/", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine("  <title>Amadeus 盲测评审</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    :root { color-scheme: light dark; font-family: system-ui, -apple-system, 'Segoe UI', sans-serif; }");
        sb.AppendLine("    body { max-width: 960px; margin: 24px auto; padding: 0 16px; line-height: 1.6; }");
        sb.AppendLine("    .scene { border: 1px solid #8884; border-radius: 10px; padding: 16px; margin-bottom: 20px; }");
        sb.AppendLine("    .meta { opacity: 0.75; font-size: 0.92em; margin-bottom: 6px; }");
        sb.AppendLine("    .heard { font-weight: 600; font-size: 1.05em; margin-bottom: 12px; }");
        sb.AppendLine("    .option { display: block; border: 1px solid #8883; border-radius: 8px; padding: 10px 12px; margin: 8px 0; cursor: pointer; }");
        sb.AppendLine("    .option:hover { border-color: #4a90e2; }");
        sb.AppendLine("    .failed { opacity: 0.65; font-style: italic; }");
        sb.AppendLine("    details { margin-top: 6px; font-size: 0.9em; opacity: 0.85; }");
        sb.AppendLine("    textarea { width: 100%; min-height: 54px; margin-top: 8px; box-sizing: border-box; padding: 8px; }");
        sb.AppendLine("    .actions { display: flex; gap: 12px; align-items: center; margin: 24px 0; flex-wrap: wrap; }");
        sb.AppendLine("    button { padding: 10px 18px; border-radius: 8px; border: 1px solid #8886; cursor: pointer; font-size: 1em; }");
        sb.AppendLine("    #summary { display: none; border: 2px solid #4a90e2; border-radius: 10px; padding: 16px; margin-top: 20px; }");
        sb.AppendLine("    table { width: 100%; border-collapse: collapse; margin-top: 12px; }");
        sb.AppendLine("    th, td { text-align: left; padding: 8px; border-bottom: 1px solid #8883; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <h1>Amadeus 盲测评审</h1>");
        sb.AppendLine("  <p>所有回答已打乱顺序并隐藏身份。每题选一个最像她的回答，可写备注；全部做完后点击下方按钮汇总。</p>");
        sb.AppendLine("  <div id=\"scenes\"></div>");
        sb.AppendLine("  <div class=\"actions\">");
        sb.AppendLine("    <button id=\"finishBtn\" type=\"button\">完成评审并统计</button>");
        sb.AppendLine("    <span id=\"progress\"></span>");
        sb.AppendLine("  </div>");
        sb.AppendLine("  <section id=\"summary\">");
        sb.AppendLine("    <h2>统计结果</h2>");
        sb.AppendLine("    <div id=\"tally\"></div>");
        sb.AppendLine("    <div class=\"actions\">");
        sb.AppendLine("      <label>完成后可载入 key.json 揭晓对应关系：<input id=\"keyFile\" type=\"file\" accept=\".json\" /></label>");
        sb.AppendLine("      <button id=\"exportBtn\" type=\"button\">导出我的选择与备注</button>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </section>");
        sb.Append("  <script id=\"audition-data\" type=\"application/json\">").Append(safeJson).AppendLine("</script>");
        sb.AppendLine("""
  <script>
    const data = JSON.parse(document.getElementById('audition-data').textContent);
    const container = document.getElementById('scenes');
    const progressEl = document.getElementById('progress');
    const summaryEl = document.getElementById('summary');
    const tallyEl = document.getElementById('tally');
    const picks = {};
    const notes = {};
    let revealedKey = null;

    function esc(s) {
      return String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
    }

    function updateProgress() {
      const done = Object.keys(picks).length;
      progressEl.textContent = `已选 ${done} / ${data.scenes.length}`;
    }

    data.scenes.forEach((scene, sIdx) => {
      const card = document.createElement('section');
      card.className = 'scene';
      let html = `<div class="meta">场景 ${sIdx + 1} · ${esc(scene.id)}${scene.context ? ' · ' + esc(scene.context) : ''}</div>`;
      html += `<div class="heard">听到：${esc(scene.heard)}</div>`;
      scene.options.forEach(opt => {
        html += `<label class="option${opt.failed ? ' failed' : ''}">`
          + `<input type="radio" name="pick_${esc(scene.id)}" value="${esc(opt.optionId)}" /> `
          + `<strong>${esc(opt.label)}</strong>：${esc(opt.spoken)}`
          + (opt.inner ? `<details><summary>内心</summary><pre style="white-space:pre-wrap;margin:6px 0 0;">${esc(opt.inner)}</pre></details>` : '')
          + `</label>`;
      });
      html += `<textarea data-note="${esc(scene.id)}" placeholder="备注（可选）"></textarea>`;
      card.innerHTML = html;
      card.querySelectorAll('input[type="radio"]').forEach(r => {
        r.addEventListener('change', () => { picks[scene.id] = r.value; updateProgress(); });
      });
      card.querySelector('textarea').addEventListener('input', e => { notes[scene.id] = e.target.value; });
      container.appendChild(card);
    });
    updateProgress();

    function renderTally() {
      const counts = {};
      data.groups.forEach(g => counts[g] = 0);
      data.scenes.forEach(scene => {
        const pickedId = picks[scene.id];
        const opt = scene.options.find(o => o.optionId === pickedId);
        if (opt) counts[opt.groupId] = (counts[opt.groupId] || 0) + 1;
      });
      const keyMap = {};
      if (revealedKey && Array.isArray(revealedKey.groups)) {
        revealedKey.groups.forEach(g => keyMap[g.blindGroupId] = g);
      }
      let html = '<table><thead><tr><th>盲测组</th><th>被选中次数</th>' + (revealedKey ? '<th>揭晓</th>' : '') + '</tr></thead><tbody>';
      data.groups.forEach(g => {
        const k = keyMap[g];
        const revealCell = revealedKey ? `<td>${k ? esc(k.modelName + ' [' + k.source + ']') : '-'}</td>` : '';
        html += `<tr><td>${esc(g)}</td><td>${counts[g] || 0}</td>${revealCell}</tr>`;
      });
      html += '</tbody></table>';
      tallyEl.innerHTML = html;
    }

    document.getElementById('finishBtn').addEventListener('click', () => {
      if (Object.keys(picks).length < data.scenes.length) {
        if (!confirm(`还有 ${data.scenes.length - Object.keys(picks).length} 题未选，确定提前统计吗？`)) return;
      }
      summaryEl.style.display = 'block';
      renderTally();
      summaryEl.scrollIntoView({ behavior: 'smooth' });
    });

    document.getElementById('keyFile').addEventListener('change', async e => {
      const file = e.target.files && e.target.files[0];
      if (!file) return;
      revealedKey = JSON.parse(await file.text());
      renderTally();
    });

    document.getElementById('exportBtn').addEventListener('click', () => {
      const blob = new Blob([JSON.stringify({ picks, notes }, null, 2)], { type: 'application/json' });
      const a = document.createElement('a');
      a.href = URL.createObjectURL(blob);
      a.download = 'audition-picks.json';
      a.click();
    });
  </script>
</body>
</html>
""");
        return sb.ToString();
    }
}
