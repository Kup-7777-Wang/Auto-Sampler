using System.Collections.Specialized;

namespace Autosampler.Application.Injection;

internal sealed class InjectionRunCursor
{
    public int NextIndex { get; private set; }

    public void RecordAttempt(int index)
    {
        if (index >= NextIndex)
            NextIndex = index + 1;
    }

    public void Update(NotifyCollectionChangedEventArgs change)
    {
        switch (change.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                NextIndex = 0;
                break;
            case NotifyCollectionChangedAction.Add:
                ShiftForInsertion(change.NewStartingIndex, change.NewItems!.Count);
                break;
            case NotifyCollectionChangedAction.Remove:
                ShiftForRemoval(change.OldStartingIndex, change.OldItems!.Count);
                break;
            case NotifyCollectionChangedAction.Move:
                ShiftForRemoval(change.OldStartingIndex, change.OldItems!.Count);
                ShiftForInsertion(change.NewStartingIndex, change.NewItems!.Count);
                break;
        }
    }

    private void ShiftForRemoval(int index, int count)
    {
        if (index < NextIndex)
            NextIndex -= Math.Min(count, NextIndex - index);
    }

    private void ShiftForInsertion(int index, int count)
    {
        if (index < NextIndex)
            NextIndex += count;
    }
}
