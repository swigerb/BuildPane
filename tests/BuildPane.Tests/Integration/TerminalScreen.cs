using System.Text;

namespace BuildPane.Tests.Integration;

internal sealed class TerminalScreen(int width, int height)
{
    private readonly object gate = new();
    private char[,] cells = new char[height, width];
    private int row, column, savedRow, savedColumn, width = width, height = height;
    private bool wrap;
    private readonly StringBuilder escape = new();
    private int mode;

    internal string Text
    {
        get
        {
            lock (gate)
            {
                var output = new StringBuilder();
                for (int y = 0; y < height; y++)
                {
                    if (y > 0) output.Append('\n');
                    for (int x = 0; x < width; x++) output.Append(cells[y, x] == '\0' ? ' ' : cells[y, x]);
                }
                return output.ToString();
            }
        }
    }

    internal void Resize(int columns, int rows)
    {
        lock (gate)
        {
            var next = new char[rows, columns];
            for (int y = 0; y < Math.Min(rows, height); y++)
                for (int x = 0; x < Math.Min(columns, width); x++) next[y, x] = cells[y, x];
            cells = next; width = columns; height = rows; row = Math.Min(row, height - 1); column = Math.Min(column, width - 1); wrap = false;
        }
    }

    internal void Write(ReadOnlySpan<char> text)
    {
        lock (gate)
        {
            foreach (char c in text)
            {
                if (mode == 4) { if (c is '\\' or '\a') mode = 0; else if (c != '\u001b') mode = 3; continue; }
                if (mode == 3) { if (c == '\a') mode = 0; else if (c == '\u001b') mode = 4; continue; }
                if (mode == 2) { if (c is >= '@' and <= '~') { Csi(c); mode = 0; } else escape.Append(c); continue; }
                if (mode == 1)
                {
                    if (c == '[') { mode = 2; escape.Clear(); continue; }
                    if (c == ']') { mode = 3; continue; }
                    if (c == '7') { savedRow = row; savedColumn = column; }
                    if (c == '8') { row = savedRow; column = savedColumn; }
                    if (c == 'D') NextRow();
                    if (c == 'E') { column = 0; NextRow(); }
                    if (c == 'M') row = Math.Max(0, row - 1);
                    if (c == 'c') { Clear(0, 0, width - 1, height - 1); row = column = 0; }
                    mode = 0; continue;
                }
                if (c == '\u001b') { mode = 1; continue; }
                if (c == '\r') { column = 0; wrap = false; continue; }
                if (c == '\n') { column = 0; NextRow(); wrap = false; continue; }
                if (c == '\b') { column = Math.Max(0, column - 1); wrap = false; continue; }
                if (c == '\t') { column = Math.Min(width - 1, (column / 8 + 1) * 8); continue; }
                if (c < ' ' || c is '\uFEFF' or '\u200d') continue;
                if (char.IsHighSurrogate(c)) continue;
                if (char.IsLowSurrogate(c) || c is '\uFE0F' or >= '\u0300' and <= '\u036F') continue;
                if (wrap) { column = 0; NextRow(); wrap = false; }
                cells[row, column] = c;
                if (column == width - 1) wrap = true; else column++;
            }
        }
    }

    private void NextRow()
    {
        if (row < height - 1) row++;
        else
        {
            for (int y = 1; y < height; y++)
                for (int x = 0; x < width; x++) cells[y - 1, x] = cells[y, x];
            for (int x = 0; x < width; x++) cells[height - 1, x] = '\0';
        }
    }

    private void Csi(char command)
    {
        string value = escape.ToString();
        if (value.Length > 0 && value[0] is '?' or '>' or '=') return;
        string[] parts = value.Split(';');
        int Number(int index, int fallback = 0) => index < parts.Length && int.TryParse(parts[index], out int number) ? number : fallback;
        switch (command)
        {
            case 'A': row = Math.Max(0, row - Math.Max(1, Number(0, 1))); wrap = false; break;
            case 'B': row = Math.Min(height - 1, row + Math.Max(1, Number(0, 1))); wrap = false; break;
            case 'C': column = Math.Min(width - 1, column + Math.Max(1, Number(0, 1))); wrap = false; break;
            case 'D': column = Math.Max(0, column - Math.Max(1, Number(0, 1))); wrap = false; break;
            case 'E': row = Math.Min(height - 1, row + Math.Max(1, Number(0, 1))); column = 0; wrap = false; break;
            case 'F': row = Math.Max(0, row - Math.Max(1, Number(0, 1))); column = 0; wrap = false; break;
            case 'G': column = Math.Clamp(Number(0, 1) - 1, 0, width - 1); wrap = false; break;
            case 'd': row = Math.Clamp(Number(0, 1) - 1, 0, height - 1); wrap = false; break;
            case 'H' or 'f': row = Math.Clamp(Number(0, 1) - 1, 0, height - 1); column = Math.Clamp(Number(1, 1) - 1, 0, width - 1); wrap = false; break;
            case 'J':
                if (Number(0) == 0) { Clear(column, row, width - 1, row); if (row + 1 < height) Clear(0, row + 1, width - 1, height - 1); }
                if (Number(0) == 1) { if (row > 0) Clear(0, 0, width - 1, row - 1); Clear(0, row, column, row); }
                if (Number(0) == 2 || Number(0) == 3) Clear(0, 0, width - 1, height - 1);
                break;
            case 'K':
                if (Number(0) == 0) Clear(column, row, width - 1, row);
                if (Number(0) == 1) Clear(0, row, column, row);
                if (Number(0) == 2) Clear(0, row, width - 1, row);
                break;
            case 'X': Clear(column, row, Math.Min(width - 1, column + Math.Max(1, Number(0, 1)) - 1), row); break;
            case 's': savedRow = row; savedColumn = column; break;
            case 'u': row = savedRow; column = savedColumn; break;
        }
    }

    private void Clear(int left, int top, int right, int bottom)
    {
        for (int y = top; y <= bottom; y++)
            for (int x = left; x <= right; x++) cells[y, x] = '\0';
    }
}
