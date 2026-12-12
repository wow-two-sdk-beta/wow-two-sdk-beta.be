using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace WoD.Sdk.Beta.Be.Data.EntityFrameworkCore.Tracking;

/// <summary>Records the tracked entities before a unit of work, so a rollback can detach only what that work touched.</summary>
/// <remarks>Described in <c>Data/EntityFrameworkCore/Tracking/tracking.md</c>.</remarks>
public sealed class ChangeTrackerCheckpoint
{
    private readonly DbContext _context;
    private readonly Dictionary<object, EntrySnapshot> _captured = new(ReferenceEqualityComparer.Instance);

    private ChangeTrackerCheckpoint(DbContext context)
    {
        _context = context;
    }

    /// <summary>Records every tracked entity's state, property values and collection members; runs DetectChanges first.</summary>
    /// <param name="context">The context whose tracker is recorded.</param>
    public static ChangeTrackerCheckpoint Capture(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var checkpoint = new ChangeTrackerCheckpoint(context);
        context.ChangeTracker.DetectChanges();
        foreach (EntityEntry entry in context.ChangeTracker.Entries())
        {
            var values = new List<(IProperty Property, object? Value)>();
            foreach (PropertyEntry property in entry.Properties)
            {
                values.Add((property.Metadata, property.Metadata.GetValueComparer().Snapshot(property.CurrentValue)));
            }
            var memberships = new List<(string Navigation, HashSet<object> Members)>();
            foreach (NavigationEntry navigation in entry.Navigations)
            {
                if (navigation.Metadata.IsCollection)
                {
                    memberships.Add((navigation.Metadata.Name, new HashSet<object>(Targets(navigation), ReferenceEqualityComparer.Instance)));
                }
            }
            checkpoint._captured[entry.Entity] = new EntrySnapshot(entry.State, entry.Metadata.GetComplexProperties().Any(), values, memberships);
        }
        return checkpoint;
    }

    /// <summary>Detaches every entity the work since <see cref="Capture"/> added, changed, deleted, reached or whose collection members changed; keeps the rest tracked.</summary>
    /// <returns>How many entities were detached.</returns>
    public int Restore()
    {
        _context.ChangeTracker.DetectChanges();
        List<EntityEntry> entries = _context.ChangeTracker.Entries().ToList();
        var kept = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (EntityEntry entry in entries)
        {
            if (IsUntouched(entry))
            {
                kept.Add(entry.Entity);
            }
        }

        Dictionary<object, object> ownerOf = MapOwners(entries);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (EntityEntry entry in entries)
            {
                if (kept.Contains(entry.Entity) && ReachesOutside(entry, kept, ownerOf))
                {
                    kept.Remove(entry.Entity);
                    changed = true;
                }
            }
        }

        int detached = 0;
        foreach (EntityEntry entry in entries.Where(entry => !kept.Contains(entry.Entity)).OrderBy(entry => entry.Metadata.IsOwned() ? 0 : 1))
        {
            entry.State = EntityState.Detached;
            detached++;
        }
        return detached;
    }

    private bool IsUntouched(EntityEntry entry)
    {
        if (!_captured.TryGetValue(entry.Entity, out EntrySnapshot? snapshot)
            || snapshot.State != EntityState.Unchanged || entry.State != EntityState.Unchanged || snapshot.HasComplex)
        {
            return false;
        }
        foreach ((IProperty property, object? value) in snapshot.Values)
        {
            if (!property.GetValueComparer().Equals(value, entry.Property(property.Name).CurrentValue))
            {
                return false;
            }
        }
        foreach ((string navigation, HashSet<object> members) in snapshot.Memberships)
        {
            if (!members.SetEquals(Targets(entry.Collection(navigation))))
            {
                return false;
            }
        }
        return true;
    }

    private static Dictionary<object, object> MapOwners(List<EntityEntry> entries)
    {
        var ownerOf = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        foreach (EntityEntry entry in entries)
        {
            foreach (NavigationEntry navigation in entry.Navigations)
            {
                if (navigation.Metadata is not INavigation { ForeignKey.IsOwnership: true, IsOnDependent: false })
                {
                    continue;
                }
                foreach (object target in Targets(navigation))
                {
                    ownerOf[target] = entry.Entity;
                }
            }
        }
        return ownerOf;
    }

    private static bool ReachesOutside(EntityEntry entry, HashSet<object> kept, Dictionary<object, object> ownerOf)
    {
        if (entry.Metadata.IsOwned() && (!ownerOf.TryGetValue(entry.Entity, out object? owner) || !kept.Contains(owner)))
        {
            return true;
        }
        foreach (NavigationEntry navigation in entry.Navigations)
        {
            foreach (object target in Targets(navigation))
            {
                if (!kept.Contains(target))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static IEnumerable<object> Targets(NavigationEntry navigation)
    {
        if (navigation.CurrentValue is not { } value)
        {
            yield break;
        }
        if (!navigation.Metadata.IsCollection)
        {
            yield return value;
            yield break;
        }
        foreach (object? item in (IEnumerable)value)
        {
            if (item is not null)
            {
                yield return item;
            }
        }
    }

    private sealed record EntrySnapshot(
        EntityState State,
        bool HasComplex,
        IReadOnlyList<(IProperty Property, object? Value)> Values,
        IReadOnlyList<(string Navigation, HashSet<object> Members)> Memberships);
}
