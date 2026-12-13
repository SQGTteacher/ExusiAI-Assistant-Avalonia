using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Editing;

/// <summary>
/// 富文本编辑缓冲：编辑器里始终是纯文本，格式按「字符」保存。
/// 文本变化时用前后缀 diff 把样式迁移到新内容上，因此选中改格式与继续输入互不干扰。
/// 不依赖 Avalonia，可直接单测。
/// </summary>
public sealed class RichTextBuffer
{
    private string text = string.Empty;
    private List<RichRun> runs = [];

    public string Text => text;

    public IReadOnlyList<RichRun> Runs => runs;

    public void Reset(IEnumerable<RichRun>? source)
    {
        runs = source is null ? [] : source.Select(Clone).ToList();
        text = string.Concat(runs.Select(run => run.Text));
        Compact();
    }

    public List<RichRun> Snapshot() => runs.Select(Clone).ToList();

    /// <summary>编辑器纯文本变化：保留未被编辑部分的格式，新输入继承插入点前的样式。</summary>
    public void UpdateText(string? newText)
    {
        newText ??= string.Empty;
        if (string.Equals(newText, text, StringComparison.Ordinal))
        {
            return;
        }

        var (prefix, oldEnd, newEnd) = Diff(text, newText);
        var styles = Explode(runs);
        var removed = oldEnd - prefix;
        var inserted = newEnd - prefix;
        if (removed < 0 || inserted < 0 || prefix + removed > styles.Length)
        {
            // 理论不可达；保守退化：整体重建为纯文本。
            text = newText;
            runs = newText.Length == 0 ? [] : [new RichRun { Text = newText }];
            return;
        }

        var inherited = prefix > 0 ? styles[prefix - 1] : CharStyle.Default;
        var merged = new CharStyle[styles.Length - removed + inserted];
        Array.Copy(styles, 0, merged, 0, prefix);
        for (var i = 0; i < inserted; i++)
        {
            merged[prefix + i] = inherited.Clone();
        }

        Array.Copy(styles, oldEnd, merged, prefix + inserted, styles.Length - oldEnd);

        text = newText;
        runs = Collapse(merged);
    }

    public bool ApplyBold(int start, int length)
    {
        return Mutate(start, length, static (styles, begin, count) =>
        {
            var allBold = true;
            for (var i = begin; i < begin + count; i++)
            {
                if (!styles[i].Bold)
                {
                    allBold = false;
                    break;
                }
            }

            var target = !allBold;
            for (var i = begin; i < begin + count; i++)
            {
                styles[i].Bold = target;
            }
        });
    }

    public bool ApplyColor(int start, int length, string? color)
    {
        return Mutate(start, length, (styles, begin, count) =>
        {
            for (var i = begin; i < begin + count; i++)
            {
                styles[i].Color = color;
            }
        });
    }

    public bool ApplyHighlight(int start, int length, string? highlight)
    {
        return Mutate(start, length, (styles, begin, count) =>
        {
            for (var i = begin; i < begin + count; i++)
            {
                styles[i].Highlight = highlight;
            }
        });
    }

    public bool ApplyScale(int start, int length, double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            return false;
        }

        return Mutate(start, length, (styles, begin, count) =>
        {
            for (var i = begin; i < begin + count; i++)
            {
                styles[i].Scale = Math.Clamp(styles[i].Scale * factor, 0.75, 1.75);
            }
        });
    }

    public bool ClearFormatting(int start, int length) =>
        Mutate(start, length, static (styles, begin, count) =>
        {
            for (var i = begin; i < begin + count; i++)
            {
                styles[i].Bold = false;
                styles[i].Color = null;
                styles[i].Highlight = null;
                styles[i].Scale = 1.0;
            }
        });

    private bool Mutate(int start, int length, Action<CharStyle[], int, int> mutate)
    {
        if (text.Length == 0 || length <= 0)
        {
            return false;
        }

        start = Math.Clamp(start, 0, text.Length - 1);
        length = Math.Clamp(length, 1, text.Length - start);

        var styles = Explode(runs);
        if (styles.Length != text.Length)
        {
            return false;
        }

        // 规范化后的范围交给回调，回调不能再用调用方传入的原始区间。
        mutate(styles, start, length);
        runs = Collapse(styles);
        return true;
    }

    private static CharStyle[] Explode(IReadOnlyList<RichRun> source)
    {
        var total = 0;
        foreach (var run in source)
        {
            total += run.Text?.Length ?? 0;
        }

        var styles = new CharStyle[total];
        var index = 0;
        foreach (var run in source)
        {
            var value = run.Text ?? string.Empty;
            for (var i = 0; i < value.Length; i++)
            {
                styles[index++] = new CharStyle
                {
                    Bold = run.Bold,
                    Color = string.IsNullOrWhiteSpace(run.Color) ? null : run.Color,
                    Highlight = string.IsNullOrWhiteSpace(run.Highlight) ? null : run.Highlight,
                    Scale = run.Scale <= 0 ? 1.0 : run.Scale,
                };
            }
        }

        return styles;
    }

    private List<RichRun> Collapse(CharStyle[] styles)
    {
        var result = new List<RichRun>();
        if (styles.Length == 0 || text.Length != styles.Length)
        {
            return result;
        }

        var start = 0;
        for (var i = 1; i <= styles.Length; i++)
        {
            if (i == styles.Length || !styles[i].SameAs(styles[start]))
            {
                result.Add(new RichRun
                {
                    Text = text.Substring(start, i - start),
                    Bold = styles[start].Bold,
                    Color = styles[start].Color,
                    Highlight = styles[start].Highlight,
                    Scale = styles[start].Scale,
                });
                start = i;
            }
        }

        return result;
    }

    private void Compact()
    {
        if (runs.Count == 0)
        {
            return;
        }

        var styles = Explode(runs);
        if (styles.Length == text.Length)
        {
            runs = Collapse(styles);
        }
    }

    private static RichRun Clone(RichRun run) => new()
    {
        Text = run.Text ?? string.Empty,
        Bold = run.Bold,
        Color = run.Color,
        Highlight = run.Highlight,
        Scale = run.Scale <= 0 ? 1.0 : run.Scale,
    };

    private static (int Prefix, int OldEnd, int NewEnd) Diff(string oldText, string newText)
    {
        var max = Math.Min(oldText.Length, newText.Length);
        var prefix = 0;
        while (prefix < max && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        var oldEnd = oldText.Length;
        var newEnd = newText.Length;
        while (oldEnd > prefix && newEnd > prefix && oldText[oldEnd - 1] == newText[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }

        return (prefix, oldEnd, newEnd);
    }

    private sealed class CharStyle
    {
        public static readonly CharStyle Default = new();

        public bool Bold { get; set; }

        public string? Color { get; set; }

        public string? Highlight { get; set; }

        public double Scale { get; set; } = 1.0;

        public bool SameAs(CharStyle other) =>
            Bold == other.Bold
            && string.Equals(Color, other.Color, StringComparison.Ordinal)
            && string.Equals(Highlight, other.Highlight, StringComparison.Ordinal)
            && Math.Abs(Scale - other.Scale) < 0.001;

        public CharStyle Clone() => new()
        {
            Bold = Bold,
            Color = Color,
            Highlight = Highlight,
            Scale = Scale,
        };
    }
}
