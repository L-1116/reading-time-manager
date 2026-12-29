using ReadingTimeManager.Core;

namespace ReadingTimeManager;

internal sealed class HistorySession(ReadingHistory original)
{
    private readonly Stack<ReadingHistory> undo = new();

    public ReadingHistory History { get; private set; } = original;
    public bool CanUndo => undo.Count > 0;

    public void Merge(IReadOnlyCollection<Book> books, string title, string id)
    {
        var edited = History.MergeBooks(books, title, id);
        undo.Push(History);
        History = edited;
    }

    public bool Undo()
    {
        if (!undo.TryPop(out var previous)) return false;
        History = previous;
        return true;
    }
}
