using System.Drawing;
using System.Runtime.InteropServices;

namespace RemoteControl.Core.Video;

/// <summary>
/// Детекция изменений по сетке тайлов: сравнение двух кадров и склейка соседних
/// изменившихся тайлов в прямоугольники, чтобы не кодировать каждый тайл отдельным JPEG.
/// </summary>
public static class TileDiffer
{
    /// <summary>Прямоугольники, закрывающие все изменившиеся тайлы (не более maxRects).</summary>
    public static List<Rectangle> ComputeDirtyRects(FrameBuffer? previous, FrameBuffer current, int tileSize,
        int maxRects, List<Rectangle>? destination = null)
    {
        var result = destination ?? [];
        result.Clear();

        var full = new Rectangle(0, 0, current.Width, current.Height);
        if (previous is null || previous.Width != current.Width || previous.Height != current.Height)
        {
            result.Add(full);
            return result;
        }

        var columns = (current.Width + tileSize - 1) / tileSize;
        var rows = (current.Height + tileSize - 1) / tileSize;
        if (columns * rows > 1_000_000)
        {
            result.Add(full);
            return result;
        }

        var dirty = new bool[columns * rows];
        var anyDirty = false;

        unsafe
        {
            var left = (byte*)previous.Bits;
            var right = (byte*)current.Bits;
            var previousStride = previous.Stride;
            var currentStride = current.Stride;

            for (var ty = 0; ty < rows; ty++)
            {
                var y0 = ty * tileSize;
                var y1 = Math.Min(y0 + tileSize, current.Height);
                for (var tx = 0; tx < columns; tx++)
                {
                    var x0 = tx * tileSize;
                    var x1 = Math.Min(x0 + tileSize, current.Width);
                    if (IsTileDirty(left, right, previousStride, currentStride, x0, y0, x1, y1))
                    {
                        dirty[(ty * columns) + tx] = true;
                        anyDirty = true;
                    }
                }
            }
        }

        if (!anyDirty)
        {
            return result;
        }

        // Проход 1: склейка по строкам тайлов.
        var rowRects = new List<(int Row, int Left, int Right)>();
        for (var ty = 0; ty < rows; ty++)
        {
            var runStart = -1;
            for (var tx = 0; tx <= columns; tx++)
            {
                var isDirty = tx < columns && dirty[(ty * columns) + tx];
                if (isDirty && runStart < 0)
                {
                    runStart = tx;
                }
                else if (!isDirty && runStart >= 0)
                {
                    rowRects.Add((ty, runStart, tx - 1));
                    runStart = -1;
                }
            }
        }

        // Проход 2: вертикальная склейка одинаковых по X диапазонов соседних строк.
        var merged = new List<(int Top, int Bottom, int Left, int Right)>();
        foreach (var (row, startX, endX) in rowRects)
        {
            var mergedInto = false;
            for (var i = merged.Count - 1; i >= 0; i--)
            {
                var candidate = merged[i];
                if (candidate.Bottom == row - 1 && candidate.Left == startX && candidate.Right == endX)
                {
                    merged[i] = (candidate.Top, row, startX, endX);
                    mergedInto = true;
                    break;
                }
            }

            if (!mergedInto)
            {
                merged.Add((row, row, startX, endX));
            }
        }

        if (merged.Count > maxRects)
        {
            // Слишком «рваная» картина — дешевле отправить кадр целиком.
            result.Add(full);
            return result;
        }

        foreach (var (top, bottom, startX, endX) in merged)
        {
            var x = startX * tileSize;
            var y = top * tileSize;
            var width = Math.Min((endX + 1) * tileSize, current.Width) - x;
            var height = Math.Min((bottom + 1) * tileSize, current.Height) - y;
            result.Add(new Rectangle(x, y, width, height));
        }

        return result;
    }

    private static unsafe bool IsTileDirty(byte* left, byte* right, int leftStride, int rightStride, int x0, int y0,
        int x1, int y1)
    {
        // Допуск против шума сжатия/сглаживания: считаем тайл изменённым при заметной разнице.
        const int tolerance = 8;
        const int maxDifference = 24;

        var bytes = (x1 - x0) * 4;
        var accumulated = 0;
        for (var y = y0; y < y1; y++)
        {
            var leftRow = left + (y * leftStride) + (x0 * 4);
            var rightRow = right + (y * rightStride) + (x0 * 4);
            var index = 0;
            for (var b = 0; b < bytes; b++)
            {
                var delta = leftRow[b] - rightRow[b];
                if (delta < 0)
                {
                    delta = -delta;
                }

                if (delta <= tolerance)
                {
                    continue;
                }

                accumulated += delta;
                index++;
                if (accumulated > maxDifference * 12 && index > 12)
                {
                    return true;
                }
            }
        }

        return accumulated > maxDifference * 12;
    }

    /// <summary>Копирование области из текущего кадра в «предыдущий» (без полного копирования).</summary>
    public static void CommitRegions(FrameBuffer previous, FrameBuffer current, IReadOnlyList<Rectangle> regions)
    {
        foreach (var region in regions)
        {
            previous.CopyRegionFrom(current, region);
        }
    }

    /// <summary>Проверка, отличается ли кадр заметно для человека (для оценки загрузки канала).</summary>
    public static bool AreSignificantlyDifferent(FrameBuffer? previous, FrameBuffer current)
    {
        if (previous is null || previous.Width != current.Width || previous.Height != current.Height)
        {
            return true;
        }

        unsafe
        {
            var left = (byte*)previous.Bits;
            var right = (byte*)current.Bits;
            var length = current.ByteLength;
            var different = 0;
            for (var i = 0; i < length; i += 16)
            {
                var delta = left[i] - right[i];
                if (delta < 0)
                {
                    delta = -delta;
                }

                if (delta > 16)
                {
                    different++;
                    if (different > 2000)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
