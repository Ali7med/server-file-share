sealed record TextEntry(int Id, string Text, string From, DateTime SharedUtc);

sealed record TextRequest(string? Text);

/// <summary>Shared text snippets. Kept in memory only, so a pasted password never reaches the disk.</summary>
sealed class TextBoard
{
    public const int MaxLength = 100_000;
    private const int MaxEntries = 50;

    private readonly Lock _lock = new();
    private readonly List<TextEntry> _entries = [];
    private int _nextId = 1;

    public IReadOnlyList<TextEntry> List()
    {
        lock (_lock)
        {
            return _entries.AsEnumerable().Reverse().ToList();
        }
    }

    public TextEntry Add(string text, string from)
    {
        lock (_lock)
        {
            var entry = new TextEntry(_nextId++, text, from, DateTime.UtcNow);
            _entries.Add(entry);
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveAt(0);
            }

            return entry;
        }
    }

    public bool Remove(int id)
    {
        lock (_lock)
        {
            return _entries.RemoveAll(entry => entry.Id == id) > 0;
        }
    }
}
