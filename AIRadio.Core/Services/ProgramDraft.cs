using System;
using System.Collections.Generic;
using System.Linq;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

// Editing a preview never mutates the active program, the playback queue or a saved list.
internal sealed class ProgramDraft
{
    private readonly List<RecommendedTrack> _items;
    private readonly HashSet<int> _locked = [];
    internal IReadOnlyList<RecommendedTrack> Items => _items;
    internal bool IsLocked(int index) => _locked.Contains(index);
    internal int AvailableSlots => RecommendationService.ProgramSize - _locked.Count;

    internal ProgramDraft(RadioProgram? program) =>
        _items = program?.Tracks.Where(p => p.IsPlayable).Take(RecommendationService.ProgramSize).ToList() ?? [];

    internal void Toggle(int index)
    {
        if ((uint)index < (uint)_items.Count && !_locked.Remove(index)) _locked.Add(index);
    }

    internal bool Move(int index, int direction)
    {
        if (direction is not (-1 or 1) || (uint)index >= (uint)_items.Count || IsLocked(index)) return false;
        var other = index + direction;
        while (IsLocked(other)) other += direction;
        if ((uint)other >= (uint)_items.Count) return false;
        (_items[index], _items[other]) = (_items[other], _items[index]);
        return true;
    }

    internal int Replace(RadioProgram program)
    {
        var next = 0;
        var replaced = 0;
        foreach (var pick in program.Tracks.Where(p => p.IsPlayable))
        {
            while (IsLocked(next)) next++;
            if (next >= RecommendationService.ProgramSize) break;
            if (next == _items.Count) _items.Add(pick);
            else _items[next] = pick;
            next++;
            replaced++;
        }
        return replaced;
    }
}
