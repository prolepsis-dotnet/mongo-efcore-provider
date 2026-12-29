/* Copyright 2023-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MongoDB.EntityFrameworkCore.Storage;

/// <summary>
/// Puts the tracked items of owned lists back as they were if the save that renumbered them fails.
/// </summary>
/// <remarks>
/// The position of an item is part of its key, and of the keys of everything it owns. Items that moved get temporary positions and then their new
/// ones when their document is written. EF Core only discards the new ones after a failed save. It would then take the temporary ones for a change
/// that the user made to a key: the next save throws, and items disappear from the lists in memory (#433).
/// </remarks>
internal sealed class OwnedItemRenumbering
{
    // Far from the temporary positions that a save uses, which count down from -1.
    private const int FirstUnusedPosition = int.MinValue / 2;

    // The items that get a position, outer lists first, with the one they had. That of a new item is temporary.
    private readonly List<(InternalEntityEntry Item, IProperty Ordinal, object? Position)> _items = [];
    private readonly HashSet<InternalEntityEntry> _knownItems = [];

    // The items and everything below them, with the state each had. Those below come after what owns them.
    private readonly Dictionary<InternalEntityEntry, SavedState> _entries = [];

    /// <summary>
    /// Remembers <paramref name="item"/> and what it owns, before its position changes.
    /// </summary>
    public void Add(InternalEntityEntry item, IProperty ordinal)
    {
        // An item that moved is added before it gets a temporary position, and again before it gets its new one.
        if (!_knownItems.Add(item))
        {
            return;
        }

        // What is below an item that was renumbered already has been added with it.
        AddEntry(item);
        _items.Add((item, ordinal, item.GetCurrentValue(ordinal)));
    }

    private void AddEntry(InternalEntityEntry entry)
    {
        if (!_entries.TryAdd(entry, SavedState.Of(entry)))
        {
            return;
        }

        foreach (var foreignKey in entry.EntityType.GetReferencingForeignKeys())
        {
            foreach (var dependent in entry.StateManager.GetDependents(entry, foreignKey).ToList())
            {
                AddEntry((InternalEntityEntry)dependent);
            }
        }
    }

    /// <summary>
    /// Gives the items their previous positions, and everything that was added the state it had. Never throws, because the failure of the save is what
    /// has to be reported.
    /// </summary>
    public void Undo()
    {
        try
        {
            RestorePositions();
        }
        catch (InvalidOperationException)
        {
            // The entries were changed in a way that doesn't allow it. The next save of these items throws, and stores nothing.
        }

        _items.Clear();
        _knownItems.Clear();
        _entries.Clear();
    }

    private void RestorePositions()
    {
        // An item that never got another position stays as it is. EF Core would ignore the change back to the position that is still there.
        var moved = _items
            .Where(i => IsStillTracked(i.Item) && i.Item.EntityState != EntityState.Deleted && !Equals(i.Item.GetCurrentValue(i.Ordinal), i.Position))
            .ToList();

        // EF Core passes the change of a key on to the dependents that it finds by the last value of that key, so the new positions are first changed
        // back in the way they were set, and discarded only then. Items can swap positions, so every item gets an unused one in between.
        var unused = FirstUnusedPosition;
        foreach (var (item, ordinal, _) in moved)
        {
            item.SetStoreGeneratedValue(ordinal, unused--, setModified: false);
        }

        foreach (var (item, ordinal, position) in moved)
        {
            item.SetStoreGeneratedValue(ordinal, position, setModified: false);
        }

        foreach (var (entry, state) in _entries)
        {
            // One that has been deleted since then has a key that can no longer be changed.
            if (IsStillTracked(entry) && (entry.EntityState != EntityState.Deleted || state.State == EntityState.Deleted))
            {
                state.Restore(entry);
            }
        }
    }

    // An interceptor can have deleted or detached an entity because of the conflict, or cleared the change tracker, which leaves the state of the
    // entries as it was. Changing the state of such an entry would bring it back, and make the state manager miscount the changes there are to save.
    private static bool IsStillTracked(InternalEntityEntry entry)
        => entry.EntityState != EntityState.Detached
           && entry.StateManager.TryGetEntry(entry.Entity, entry.EntityType) == entry;

    private sealed record SavedState(EntityState State, List<SavedKeyProperty> Keys)
    {
        public static SavedState Of(InternalEntityEntry entry)
            => new(
                entry.EntityState,
                entry.EntityType.GetProperties()
                    .Where(p => p.IsKey() || p.IsForeignKey())
                    .Select(p => new SavedKeyProperty(p, entry.GetCurrentValue(p), entry.HasTemporaryValue(p), entry.IsModified(p)))
                    .ToList());

        public void Restore(InternalEntityEntry entry)
        {
            // What is left are the temporary positions. EF Core has the previous ones as the last known values already, so this changes no other entry.
            entry.DiscardStoreGeneratedValues();
            foreach (var key in Keys)
            {
                entry.SetProperty(key.Property, key.Value, isMaterialization: false, setModified: false);
                if (!key.IsModified)
                {
                    // Also makes the entry Unchanged if nothing else is modified.
                    entry.SetPropertyModified(key.Property, isModified: false);
                }

                entry.MarkAsTemporary(key.Property, key.IsTemporary);
            }

            if (State == EntityState.Modified && entry.EntityState == EntityState.Unchanged)
            {
                entry.SetEntityState(EntityState.Modified, modifyProperties: false);
            }
        }
    }

    private sealed record SavedKeyProperty(IProperty Property, object? Value, bool IsTemporary, bool IsModified);
}
