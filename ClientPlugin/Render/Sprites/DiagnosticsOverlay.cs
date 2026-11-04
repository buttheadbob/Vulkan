using System;
using System.Diagnostics;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Render.Sprites;

internal struct DiagnosticsStats
{
    public bool Visible;
    public double FrameMilliseconds;
    public double RawFrameMilliseconds;
    public double ProbeCpuMs;
    public double Fps;
    public uint Triangles;
    public uint Parts;
    public uint Instances;
    public uint Culled;
    public uint GpuVisible;
    public int DrawnActors;
    public int CulledActors;
    public int GpuParts;
    public uint DirectTriangles;
    public int TextRuns;
    public int TextGlyphs;
    public ulong GpuMemoryBytes;
    public ulong GpuMemoryTotalBytes;
    public int GenericBuffers;
    public int GenericInstances;
    public uint GenericInstancesDrawn;
    public int GenericInstancesCulled;
    public float GrassDrawDistance;
    public int GrassCells;
    public long GrassBytes;
    public int VoxelActors;
    public int VoxelCells;
    public int VoxelDrawnParts;
    public int VoxelPeakParts;
    public int VoxelCapHits;
    public ulong VoxelBytes;
    public uint ProbeTriangles;
    public uint ProbeParts;
    public double GpuFrameMs;
    public uint TlasInstances;
    public string AdaptiveSummary;
}

internal sealed class DiagnosticsOverlay
{
    private const int HistoryLength = 120;
    private const double SampleSeconds = 0.5;
    private const float X = 10f;
    private const float Y = 10f;
    private const float Width = 620f;
    private const float Height = 345f;
    private const float GraphHeight = 42f;
    private const float TextScale = 0.62f;

    private readonly double[] historyAverage = new double[HistoryLength];
    private readonly double[] historyMax = new double[HistoryLength];
    private readonly double[] historyTime = new double[HistoryLength];
    private int historyIndex;
    private int historyCount;
    private bool sampling;
    private double sampleStart;
    private double sampleSum;
    private double sampleMax;
    private int sampleFrames;
    private double timeNow;

    public void Draw(SpriteBatcher batcher, RenderFont font, DiagnosticsStats stats,
        Action<string, Vector2D, float> addText)
    {
        if (!stats.Visible)
        {
            Reset();
            return;
        }

        Sample(stats);

        AddSolid(batcher, X, Y, Width, Height, new Color(0f, 0f, 0f, 0.62f));
        AddSolid(batcher, X, Y, Width, 2f, new Color(0.25f, 0.8f, 1f, 1f));

        if (font == null)
            return;

        var line = 0;
        DrawCells(font, addText, ref line,
            ("Vulkan", 8f), ($"{F(stats.Fps, 5, 1)} fps", 90f),
            ($"frame {F(stats.FrameMilliseconds, 5, 2)} ms", 210f),
            ($"probe {F(stats.ProbeCpuMs, 5, 2)} ms", 390f));
        DrawCells(font, addText, ref line,
            ("GPU tris", 8f), ($"{N(stats.Triangles, 9)}", 110f),
            ("parts", 250f), ($"{N(stats.Parts, 6)}", 320f),
            ("inst", 410f), ($"{N(stats.Instances, 7)}", 470f));
        DrawCells(font, addText, ref line,
            ("Direct", 8f), ($"{N((uint)stats.DrawnActors, 4)}", 90f),
            ("culled", 190f), ($"{N((uint)stats.CulledActors, 4)}", 260f),
            ("GPU parts", 350f), ($"{N((uint)stats.GpuParts, 7)}", 460f));
        DrawCells(font, addText, ref line,
            ("GPU culled", 8f), ($"{N(stats.Culled, 5)}", 120f),
            ("visible", 230f), ($"{N(stats.GpuVisible, 5)}", 300f),
            ("direct tris", 400f), ($"{N(stats.DirectTriangles, 7)}", 500f));
        DrawCells(font, addText, ref line,
            ("Probe face", 8f), ($"{N(stats.ProbeTriangles, 9)} tris", 110f), ($"{N(stats.ProbeParts, 6)} parts", 290f));
        DrawCells(font, addText, ref line,
            ("Trees", 8f), ($"{N((uint)stats.GenericBuffers, 4)} bufs", 90f),
            ($"{N((uint)stats.GenericInstances, 6)} inst", 220f),
            ($"drawn {N(stats.GenericInstancesDrawn, 6)}", 380f),
            ($"cull {N((uint)stats.GenericInstancesCulled, 6)}", 510f));
        DrawCells(font, addText, ref line,
            ("Grass", 8f), ($"{N((uint)stats.GrassCells, 6)} cells", 90f),
            ($"mem {FormatBytes((ulong)stats.GrassBytes)}", 220f),
            ($"dist {F(stats.GrassDrawDistance, 5, 0)} m", 380f));
        DrawCells(font, addText, ref line,
            ("Voxels", 8f), ($"{N((uint)stats.VoxelActors, 2)} act", 90f),
            ($"{N((uint)stats.VoxelCells, 5)} cells", 190f),
            ($"{N((uint)stats.VoxelDrawnParts, 5)} draws", 310f),
            ($"peak {N((uint)stats.VoxelPeakParts, 5)}", 440f),
            ($"cap {N((uint)stats.VoxelCapHits, 2)}", 550f));
        DrawCells(font, addText, ref line,
            ("GPU time", 8f), ($"{F(stats.GpuFrameMs, 5, 1)} ms", 100f),
            ("RT inst", 250f), ($"{N(stats.TlasInstances, 7)}", 330f));
        if (!string.IsNullOrEmpty(stats.AdaptiveSummary))
            DrawCells(font, addText, ref line, ("RT lowered: " + stats.AdaptiveSummary, 8f));
        DrawCells(font, addText, ref line,
            ("Voxel mem", 8f), (FormatBytes(stats.VoxelBytes), 110f));
        DrawCells(font, addText, ref line,
            ("GPU text", 8f), ($"{N((uint)stats.TextRuns, 4)} runs", 90f),
            ($"{N((uint)stats.TextGlyphs, 5)} glyphs", 220f));
        var memoryPercent = stats.GpuMemoryTotalBytes > 0
            ? stats.GpuMemoryBytes * 100.0 / stats.GpuMemoryTotalBytes
            : 0;
        DrawCells(font, addText, ref line,
            ("GPU mem", 8f),
            ($"{FormatBytes(stats.GpuMemoryBytes)} / {FormatBytes(stats.GpuMemoryTotalBytes)}", 100f),
            ($"{N((uint)memoryPercent, 3)}%", 420f));
        DrawCells(font, addText, ref line,
            ("60s avg", 8f), ($"{F(AverageWindow(), 5, 2)} ms", 100f),
            ("max", 260f), ($"{F(MaxWindow(), 5, 2)} ms", 320f));

        var graphX = X + 8f;
        var graphY = Y + Height - GraphHeight - 8f;
        var graphWidth = Width - 16f;
        var step = graphWidth / HistoryLength;
        for (var i = 0; i < historyCount; i++)
        {
            var index = (historyIndex - historyCount + i + HistoryLength * 2) % HistoryLength;
            var ms = historyMax[index];
            var normalized = Math.Clamp(ms / 33.0, 0.0, 1.0);
            var h = (float)(normalized * GraphHeight);
            var color = ms < 16.7 ? new Color(0.3f, 0.9f, 0.4f, 1f)
                : ms < 33.0 ? new Color(1f, 0.8f, 0.2f, 1f)
                : new Color(1f, 0.3f, 0.3f, 1f);
            AddSolid(batcher, graphX + i * step, graphY + GraphHeight - h, Math.Max(step - 0.5f, 0.5f), h, color);
        }

        AddSolid(batcher, graphX, graphY + GraphHeight, graphWidth, 1f, new Color(1f, 1f, 1f, 0.35f));
    }

    private void Sample(DiagnosticsStats stats)
    {
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        timeNow = now;
        if (!sampling)
        {
            sampling = true;
            sampleStart = now;
        }

        var ms = stats.RawFrameMilliseconds > 0 ? stats.RawFrameMilliseconds : stats.FrameMilliseconds;
        sampleSum += ms;
        sampleMax = Math.Max(sampleMax, ms);
        sampleFrames++;

        if (now - sampleStart < SampleSeconds)
            return;

        historyAverage[historyIndex] = sampleSum / Math.Max(sampleFrames, 1);
        historyMax[historyIndex] = sampleMax;
        historyTime[historyIndex] = now;
        historyIndex = (historyIndex + 1) % HistoryLength;
        if (historyCount < HistoryLength)
            historyCount++;
        sampleStart = now;
        sampleSum = 0;
        sampleMax = 0;
        sampleFrames = 0;
    }

    private double AverageWindow()
    {
        var cutoff = timeNow - HistoryLength * SampleSeconds;
        var sum = 0.0;
        var count = 0;
        for (var i = 0; i < historyCount; i++)
        {
            if (historyTime[i] < cutoff)
                continue;
            sum += historyAverage[i];
            count++;
        }

        return count == 0 ? 0 : sum / count;
    }

    private double MaxWindow()
    {
        var cutoff = timeNow - HistoryLength * SampleSeconds;
        var max = 0.0;
        for (var i = 0; i < historyCount; i++)
        {
            if (historyTime[i] < cutoff)
                continue;
            max = Math.Max(max, historyMax[i]);
        }

        return max;
    }

    private void Reset()
    {
        historyIndex = 0;
        historyCount = 0;
        sampling = false;
        sampleStart = 0;
        sampleSum = 0;
        sampleMax = 0;
        sampleFrames = 0;
        Array.Clear(historyAverage);
        Array.Clear(historyMax);
        Array.Clear(historyTime);
    }

    // Fixed-width fields keep the laid-out text stable as values change; otherwise every digit
    // count change shifts the rest of the line and reads as stutter.
    private static string N(uint value, int width) => value.ToString("N0").PadLeft(width);

    private static string F(double value, int width, int decimals) =>
        value.ToString("F" + decimals).PadLeft(width);

    private static string FormatBytes(ulong bytes) => bytes >= 1ul << 30
        ? $"{bytes / (double)(1ul << 30):0.0} GB"
        : $"{bytes / (double)(1ul << 20):0} MB";

    // Each cell is a separate hard-placed text run at a fixed X. Changing a value's string length
    // cannot move the following cells, so the table no longer jitters while counters change.
    private static void DrawCells(RenderFont font, Action<string, Vector2D, float> addText,
        ref int line, params (string Text, float X)[] cells)
    {
        var y = Y + 10f + line * (font.GameFont.LineHeight * TextScale * 0.7783783674240112f + 2f);
        foreach (var (text, x) in cells)
            addText(text, new Vector2D(X + x, y), TextScale);
        line++;
    }

    private static void AddSolid(SpriteBatcher batcher, float x, float y, float width, float height, Color color)
    {
        batcher.Add((uint)BindlessDescriptors.TextureSlot.White, Vector2.One, color, Vector2.Zero, Vector2.UnitX,
            null, new RectangleF(x, y, width, height), ignoreBounds: true, 0,
            (uint)BindlessDescriptors.TextureSlot.White);
    }
}
