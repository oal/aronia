using System.Globalization;
using System.Text;
using Aronia.Media;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>
/// Turns a form's submissions into CSV, a batch of rows at a time so tens of thousands of rows need not be held in
/// memory (<see cref="FormSubmissionExport"/>). The file starts with a UTF-8 byte order mark and two fixed columns,
/// <c>received</c> (UTC, ISO 8601) and <c>locale</c>, followed by one column per input as it was: an input's name for
/// integrations as its header, else its label. Columns are told apart by the input's key and header, so an input that
/// changed or was removed gets a column of its own, two inputs with the same label don't merge, and an input named
/// <c>received</c> or <c>locale</c> stays its own column. A cell or header that starts with <c>=</c>, <c>+</c>, <c>-</c>,
/// <c>@</c>, a tab, a line break or the full-width forms <c>＝</c>, <c>＋</c>, <c>－</c>, <c>＠</c> gets an apostrophe
/// before it, unless it is a plain number or phone number.
/// </summary>
internal static class FormCsv
{
    public const int Batch = 250;

    public const string MediaType = "text/csv; charset=utf-8";

    internal sealed record Column(string Key, string Header);

    public static string HeaderOf(FormSubmissionAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var name = answer.Name?.Trim();
        return string.IsNullOrWhiteSpace(name) ? answer.Label : name;
    }

    /// <summary>How an answer is written in its cell: choice labels, several choices joined by "; ", a checkbox's agreed text, else its values joined by "; ".</summary>
    public static string ValueOf(FormSubmissionAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (answer.Options.Count > 0)
        {
            return string.Join("; ", answer.Options.Select(o => string.IsNullOrEmpty(o.Label) ? o.Key : o.Label));
        }
        if (answer.AgreedText is not null)
        {
            return answer.AgreedText;
        }
        return string.Join("; ", answer.Values);
    }

    /// <summary>The cell's text made harmless for a spreadsheet, without CSV quoting yet.</summary>
    public static string Plain(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        var first = value[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' or '＝' or '＋' or '－' or '＠' && !IsPlainNumberOrPhone(value))
        {
            return "'" + value;
        }
        return value;
    }

    /// <summary>
    /// Whether a text that starts with a formula character is only a number or a phone number. A leading tab or line
    /// break is never one of them.
    /// </summary>
    internal static bool IsPlainNumberOrPhone(string text)
    {
        if (text.Length == 0 || text[0] is '\t' or '\r' or '\n')
        {
            return false;
        }
        if (double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
        {
            return true;
        }
        var digits = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (c == '+' && i == 0 && text.IndexOf('+', 1) < 0)
            {
                continue;
            }
            else if (c is ' ' or '/' or '.' or '(' or ')' or '-' || c is >= '\u2010' and <= '\u2013')
            {
                continue;
            }
            else
            {
                return false;
            }
        }
        return digits is >= 5 and <= 15;
    }

    /// <summary>One CSV line: every cell made plain, then quoted by RFC 4180 rules when it holds a comma, quote or line break.</summary>
    public static string Line(IReadOnlyList<string> cells)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            var value = Plain(cells[i]);
            if (value.AsSpan().IndexOfAny(",\"\r\n") >= 0)
            {
                sb.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                sb.Append(value);
            }
        }
        return sb.ToString();
    }

    /// <summary>Opens the export: the columns are found in a first streaming pass, then the CSV is read a batch at a time.</summary>
    public static async Task<AssetResponse> OpenAsync(IStorage storage, string site, Guid form, bool? spam, DateTimeOffset now, CancellationToken ct)
    {
        var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        try
        {
            var columns = await ColumnsAsync(session, site, form, spam, now, ct).ConfigureAwait(false);
            var stream = new CsvStream(session, site, form, spam, now, columns);
            return new AssetResponse(
                stream, MediaType, null, $"\"forms-{form:D}\"", "no-store",
                MediaTypes.ContentDisposition("attachment", $"form-{form:D}.csv"), [], false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<IReadOnlyList<Column>> ColumnsAsync(IStorageSession session, string site, Guid form, bool? spam,
        DateTimeOffset now, CancellationToken ct)
    {
        var columns = new List<Column>();
        var seen = new HashSet<(string Key, string Header)>();
        (DateTimeOffset ReceivedAt, Guid Id)? after = null;
        while (true)
        {
            var rows = await session.Forms.ListChronologicalAsync(site, form, spam, now, after, Batch, ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                break;
            }
            foreach (var row in rows)
            {
                after = (row.ReceivedAt, row.Id);
                foreach (var answer in row.Answers)
                {
                    var header = HeaderOf(answer);
                    if (seen.Add((answer.Key, header)))
                    {
                        columns.Add(new Column(answer.Key, header));
                    }
                }
            }
            if (rows.Count < Batch)
            {
                break;
            }
        }
        return columns;
    }

    private sealed class CsvStream(IStorageSession session, string site, Guid form, bool? spam, DateTimeOffset now, IReadOnlyList<Column> columns) : Stream
    {
        private byte[] _pending = [];
        private int _offset;
        private bool _headerDone;
        private bool _done;
        private bool _disposed;
        private (DateTimeOffset ReceivedAt, Guid Id)? _after;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }
            if (_offset >= _pending.Length)
            {
                if (!await FillAsync(cancellationToken).ConfigureAwait(false))
                {
                    return 0;
                }
            }
            var count = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return count;
        }

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            _pending = [];
            _offset = 0;
            if (_done || _disposed)
            {
                return false;
            }
            var text = new StringBuilder();
            if (!_headerDone)
            {
                _headerDone = true;
                text.Append(Line(["received", "locale", .. columns.Select(c => c.Header)])).Append('\n');
                _pending = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];
                return _pending.Length > 0;
            }
            var rows = await session.Forms.ListChronologicalAsync(site, form, spam, now, _after, Batch, ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                _done = true;
                return false;
            }
            foreach (var row in rows)
            {
                _after = (row.ReceivedAt, row.Id);
                var cells = new string[columns.Count + 2];
                cells[0] = row.ReceivedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                cells[1] = row.Locale;
                for (var i = 0; i < columns.Count; i++)
                {
                    var column = columns[i];
                    var answer = row.Answers.FirstOrDefault(a => a.Key == column.Key && HeaderOf(a) == column.Header);
                    cells[i + 2] = answer is null ? "" : ValueOf(answer);
                }
                text.Append(Line(cells)).Append('\n');
            }
            if (rows.Count < Batch)
            {
                _done = true;
            }
            _pending = Encoding.UTF8.GetBytes(text.ToString());
            return _pending.Length > 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                await session.DisposeAsync().ConfigureAwait(false);
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
