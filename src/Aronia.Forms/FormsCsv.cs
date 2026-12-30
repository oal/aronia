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
/// before it, unless it is a plain number or phone number. A formula character after <c>;</c>, a tab or a line break
/// inside a value always gets an apostrophe, also with spaces or quotes between them. A row with an answer that has
/// no column is left out whole.
/// </summary>
internal static class FormCsv
{
    /// <summary>The most rows read from storage in one batch.</summary>
    public const int Batch = 100;

    /// <summary>The most characters of CSV built before a batch is written out.</summary>
    public const int BatchCharacters = 256 * 1024;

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

    private static bool IsFormula(char c) => c is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠';

    /// <summary>The cell's text made harmless for a spreadsheet, without CSV quoting yet.</summary>
    public static string Plain(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        var sb = new StringBuilder(value.Length + 4);
        if ((IsFormula(value[0]) || value[0] is '\t' or '\r' or '\n') && !IsPlainNumberOrPhone(value))
        {
            sb.Append('\'');
        }
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            sb.Append(c);
            if (c is ';' or '\t' or '\r' or '\n')
            {
                // A spreadsheet with ";" as its separator makes a cell after it, so a formula there needs
                // an apostrophe too. The number and phone exception holds only at the start of the value.
                var j = i + 1;
                while (j < value.Length && value[j] is ' ' or '"' or '\'')
                {
                    sb.Append(value[j]);
                    j++;
                }
                if (j < value.Length && IsFormula(value[j]))
                {
                    sb.Append('\'');
                }
                i = j - 1;
            }
        }
        return sb.ToString();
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

    /// <summary>
    /// Opens the export: the columns and the newest position are found in a first streaming pass, then the CSV is read
    /// in batches, each from a short read session of its own. Nothing is held while the client is being written to.
    /// </summary>
    public static async Task<AssetResponse> OpenAsync(IStorage storage, TimeProvider clock, string site, Guid form, bool? spam, CancellationToken ct)
    {
        var (columns, upper) = await ColumnsAsync(storage, clock, site, form, spam, ct).ConfigureAwait(false);
        var stream = new CsvStream(storage, clock, site, form, spam, upper, columns);
        return new AssetResponse(
            stream, MediaType, null, $"\"{Guid.NewGuid():N}\"", "no-store",
            MediaTypes.ContentDisposition("attachment", $"form-{form:D}.csv"), [], false);
    }

    private static FormSubmissionPosition Later(FormSubmissionPosition? current, FormSubmissionPosition candidate) =>
        current is null || candidate.ReceivedAt > current.ReceivedAt
        || (candidate.ReceivedAt == current.ReceivedAt && string.CompareOrdinal(candidate.Id.ToString("N"), current.Id.ToString("N")) > 0)
            ? candidate : current;

    private static async ValueTask<(IReadOnlyList<Column> Columns, FormSubmissionPosition? Upper)> ColumnsAsync(IStorage storage, TimeProvider clock,
        string site, Guid form, bool? spam, CancellationToken ct)
    {
        var columns = new List<Column>();
        var seen = new HashSet<(string Key, string Header)>();
        FormSubmissionPosition? upper = null;
        (DateTimeOffset ReceivedAt, Guid Id)? after = null;
        while (true)
        {
            var now = clock.GetUtcNow();
            var afterPosition = after is { } cursor ? new FormSubmissionPosition(cursor.ReceivedAt, cursor.Id) : null;
            IReadOnlyList<FormSubmissionRow> rows;
            await using (var session = await storage.BeginReadAsync(ct).ConfigureAwait(false))
            {
                rows = await session.Forms.ListAsync(site, form, spam, null, now, afterPosition, null, Batch,
                    FormSubmissionOrder.OldestFirst, includeAnswers: true, ct).ConfigureAwait(false);
            }
            if (rows.Count == 0)
            {
                break;
            }
            foreach (var row in rows)
            {
                after = (row.ReceivedAt, row.Id);
                upper = Later(upper, new FormSubmissionPosition(row.ReceivedAt, row.Id));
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
        return (columns, upper);
    }

    private sealed class CsvStream : Stream
    {
        private readonly IStorage _storage;
        private readonly TimeProvider _clock;
        private readonly string _site;
        private readonly Guid _form;
        private readonly bool? _spam;
        private readonly FormSubmissionPosition? _upper;
        private readonly IReadOnlyList<Column> _columns;
        private readonly HashSet<(string Key, string Header)> _columnKeys;
        private readonly Queue<FormSubmissionRow> _rows = new();
        private FormSubmissionPosition? _fetchedAfter;
        private bool _exhausted;
        private byte[] _pending = [];
        private int _offset;
        private bool _headerDone;
        private bool _done;
        private bool _disposed;

        public CsvStream(IStorage storage, TimeProvider clock, string site, Guid form, bool? spam,
            FormSubmissionPosition? upper, IReadOnlyList<Column> columns)
        {
            _storage = storage;
            _clock = clock;
            _site = site;
            _form = form;
            _spam = spam;
            _upper = upper;
            _columns = columns;
            _columnKeys = [.. columns.Select(c => (c.Key, c.Header))];
        }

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
            if (!_headerDone)
            {
                _headerDone = true;
                var header = Line(["received", "locale", .. _columns.Select(c => c.Header)]) + "\n";
                _pending = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(header)];
                return _pending.Length > 0;
            }
            var text = new StringBuilder();
            var written = 0;
            while (written < Batch)
            {
                if (_rows.Count == 0 && !await FetchAsync(ct).ConfigureAwait(false))
                {
                    break;
                }
                var row = _rows.Dequeue();
                if (!HasEveryColumn(row))
                {
                    // An answer with no column (a row that left spam or arrived during the export): leave the
                    // whole row out instead of writing it with an answer missing.
                    continue;
                }
                var cells = new string[_columns.Count + 2];
                cells[0] = row.ReceivedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                cells[1] = row.Locale;
                for (var i = 0; i < _columns.Count; i++)
                {
                    var column = _columns[i];
                    var answer = row.Answers.FirstOrDefault(a => a.Key == column.Key && HeaderOf(a) == column.Header);
                    cells[i + 2] = answer is null ? "" : ValueOf(answer);
                }
                text.Append(Line(cells)).Append('\n');
                written++;
                if (text.Length >= BatchCharacters)
                {
                    break;
                }
            }
            if (written == 0)
            {
                _done = true;
                return false;
            }
            _pending = Encoding.UTF8.GetBytes(text.ToString());
            return _pending.Length > 0;
        }

        private bool HasEveryColumn(FormSubmissionRow row)
        {
            foreach (var answer in row.Answers)
            {
                if (!_columnKeys.Contains((answer.Key, HeaderOf(answer))))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Reads the next batch of rows with a short read session of its own.</summary>
        private async ValueTask<bool> FetchAsync(CancellationToken ct)
        {
            if (_upper is null || _exhausted)
            {
                return false;
            }
            var now = _clock.GetUtcNow();
            IReadOnlyList<FormSubmissionRow> rows;
            await using (var session = await _storage.BeginReadAsync(ct).ConfigureAwait(false))
            {
                rows = await session.Forms.ListAsync(_site, _form, _spam, null, now, _fetchedAfter, _upper, Batch,
                    FormSubmissionOrder.OldestFirst, includeAnswers: true, ct).ConfigureAwait(false);
            }
            if (rows.Count == 0)
            {
                _exhausted = true;
                return false;
            }
            _fetchedAfter = new FormSubmissionPosition(rows[^1].ReceivedAt, rows[^1].Id);
            foreach (var row in rows)
            {
                _rows.Enqueue(row);
            }
            if (rows.Count < Batch)
            {
                _exhausted = true;
            }
            return true;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            _disposed = true;
            return base.DisposeAsync();
        }
    }
}
