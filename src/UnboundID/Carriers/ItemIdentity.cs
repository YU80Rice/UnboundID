using System;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Carriers
{
    /// <summary>
    /// The seven Item constructors, in the order Inventory/Item.cs declares them
    /// (:77, :83, :86, :119, :122, :147, :164). The strings are part of the diagnostics
    /// contract and are printed verbatim by "unboundid items" and the report file.
    ///
    /// Postfix ordering: a constructor that forwards with this(...) runs its own postfix
    /// AFTER the constructor it forwards to. Therefore a forwarding form is always the last
    /// postfix of its chain, while a terminal form may still be followed by an outer hop.
    /// </summary>
    internal static class ItemForm
    {
        internal const int IdAndFull = 0;                    // :77  Item(ushort, bool)
        internal const int AssetAndOrigin = 1;               // :83  Item(ItemAsset, EItemOrigin)  [asset channel]
        internal const int IdAndOrigin = 2;                  // :86  Item(ushort, EItemOrigin)
        internal const int IdAndFullAndQuality = 3;          // :119 Item(ushort, bool, byte)
        internal const int IdAndOriginAndQuality = 4;        // :122 Item(ushort, EItemOrigin, byte)
        internal const int IdAmountQuality = 5;              // :147 Item(ushort, byte, byte)
        internal const int IdAmountQualityState = 6;         // :164 Item(ushort, byte, byte, byte[]) [byte channel]
        internal const int Count = 7;

        private static readonly string[] Names = new string[]
        {
            "ushort,bool",
            "ItemAsset,EItemOrigin",
            "ushort,EItemOrigin",
            "ushort,bool,byte",
            "ushort,EItemOrigin,byte",
            "ushort,byte,byte",
            "ushort,byte,byte,byte[]"
        };

        // false = forwards with this(...) to the constructor named in the comment
        // (:77 -> :86, :83 -> :86, :119 -> :122); true = terminal body.
        private static readonly bool[] Terminal = new bool[]
        {
            false, // :77  : this(newID, full ? ADMIN : WORLD)
            false, // :83  : this(asset?.id ?? 0, origin)
            true,  // :86  body (calls Assets.find)
            false, // :119 : this(newID, full ? ADMIN : WORLD, newQuality)
            true,  // :122 body (calls Assets.find)
            true,  // :147 body (calls Assets.find)
            true   // :164 body, never calls Assets.find (save/network read-back)
        };

        internal static string Name(int form)
        {
            if (form < 0 || form >= Names.Length) return "unknown";
            return Names[form];
        }

        internal static bool IsTerminal(int form)
        {
            if (form < 0 || form >= Terminal.Length) return true;
            return Terminal[form];
        }

        internal static bool IsValid(int form)
        {
            return form >= 0 && form < Count;
        }

        internal static bool IsAssetChannel(int form)
        {
            return form == AssetAndOrigin;
        }

        internal static bool IsByteChannel(int form)
        {
            return form == IdAmountQualityState;
        }
    }

    /// <summary>
    /// The identity of one constructed Item as the native lookup resolved it right then.
    /// Pure data: it never holds a Unity object, so it can outlive any particular asset.
    /// </summary>
    internal sealed class ItemIdentity
    {
        internal bool Stamped;
        internal bool WasHistoricallyConfirmed;
        internal AssetIdKey Key;
        internal string SourceKey = string.Empty;
        internal string OriginName = string.Empty;
        internal string OriginDisplayName = string.Empty;
        internal string RelativePath = string.Empty;
        internal Guid Guid;
        internal string Name = string.Empty;
        internal bool InConflictGroup;
        internal string Method = string.Empty;
        internal string Reason = string.Empty;
        internal byte[] RawEntryBytes;

        internal bool HasPreservedDetails
        {
            get
            {
                return !string.IsNullOrEmpty(SourceKey)
                    || !string.IsNullOrEmpty(RelativePath)
                    || Guid != Guid.Empty
                    || !string.IsNullOrEmpty(Name)
                    || (RawEntryBytes != null && RawEntryBytes.Length > 0);
            }
        }

        internal static ItemIdentity Unstamped(EAssetType type, ushort id, string method, string reason)
        {
            ItemIdentity identity = new ItemIdentity();
            identity.Stamped = false;
            identity.WasHistoricallyConfirmed = false;
            identity.Key = new AssetIdKey(type, id);
            identity.Method = method ?? string.Empty;
            identity.Reason = reason ?? string.Empty;
            return identity;
        }

        internal static ItemIdentity FromRecord(IdentityRecord record, bool inConflictGroup, string method, string reason)
        {
            if (record == null)
            {
                return Unstamped(EAssetType.ITEM, 0, "unstamped", "no identity record was supplied");
            }

            ItemIdentity identity = new ItemIdentity();
            identity.Stamped = true;
            identity.WasHistoricallyConfirmed = true;
            identity.Key = new AssetIdKey(record.Type, record.Id);
            identity.SourceKey = record.SourceKey ?? string.Empty;
            identity.OriginName = record.OriginName ?? string.Empty;
            identity.OriginDisplayName = record.OriginDisplayName ?? string.Empty;
            identity.RelativePath = record.RelativePath ?? string.Empty;
            identity.Guid = record.Guid;
            identity.Name = record.Name ?? string.Empty;
            identity.InConflictGroup = inConflictGroup;
            identity.Method = method ?? string.Empty;
            identity.Reason = reason ?? string.Empty;
            return identity;
        }

        internal static ItemIdentity PreservedUnresolved(
            EAssetType type,
            ushort id,
            string sourceKey,
            string relativePath,
            Guid guid,
            string name,
            bool wasHistoricallyConfirmed,
            string method,
            string reason,
            byte[] rawEntryBytes = null)
        {
            ItemIdentity identity = new ItemIdentity();
            identity.Stamped = false;
            identity.WasHistoricallyConfirmed = wasHistoricallyConfirmed;
            identity.Key = new AssetIdKey(type, id);
            identity.SourceKey = sourceKey ?? string.Empty;
            identity.RelativePath = relativePath ?? string.Empty;
            identity.Guid = guid;
            identity.Name = name ?? string.Empty;
            identity.InConflictGroup = false;
            identity.Method = method ?? string.Empty;
            identity.Reason = reason ?? string.Empty;
            identity.RawEntryBytes = CopyBytesOrNull(rawEntryBytes);
            return identity;
        }

        internal static ItemIdentity CorruptedPreserved(
            EAssetType type,
            ushort id,
            byte[] rawEntryBytes,
            string method,
            string reason)
        {
            ItemIdentity identity = new ItemIdentity();
            identity.Stamped = false;
            identity.WasHistoricallyConfirmed = false;
            identity.Key = new AssetIdKey(type, id);
            identity.InConflictGroup = false;
            identity.Method = method ?? string.Empty;
            identity.Reason = reason ?? string.Empty;
            identity.RawEntryBytes = CopyBytesOrNull(rawEntryBytes);
            return identity;
        }

        internal ItemIdentity Clone()
        {
            ItemIdentity copy = new ItemIdentity();
            copy.Stamped = Stamped;
            copy.WasHistoricallyConfirmed = WasHistoricallyConfirmed;
            copy.Key = Key;
            copy.SourceKey = SourceKey ?? string.Empty;
            copy.OriginName = OriginName ?? string.Empty;
            copy.OriginDisplayName = OriginDisplayName ?? string.Empty;
            copy.RelativePath = RelativePath ?? string.Empty;
            copy.Guid = Guid;
            copy.Name = Name ?? string.Empty;
            copy.InConflictGroup = InConflictGroup;
            copy.Method = Method ?? string.Empty;
            copy.Reason = Reason ?? string.Empty;
            copy.RawEntryBytes = CopyBytesOrNull(RawEntryBytes);
            return copy;
        }

        private static byte[] CopyBytesOrNull(byte[] source)
        {
            if (source == null)
            {
                return null;
            }

            byte[] copy = new byte[source.Length];
            if (source.Length > 0)
            {
                Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            }
            return copy;
        }

        internal string Describe()
        {
            if (!Stamped)
            {
                if (Reason.Length > 0) return "unstamped (" + Method + ": " + Reason + ")";
                return "unstamped (" + Method + ")";
            }

            string guid = Guid == Guid.Empty ? "(no guid)" : Guid.ToString();
            string conflict = InConflictGroup ? " | conflict-id" : string.Empty;
            return Key.ToString() + " [" + SourceKey + " :: " + RelativePath + "] guid " + guid + " | " + Name + conflict;
        }
    }

    /// <summary>
    /// Resolves a bare ushort to an identity. The production implementation is
    /// <see cref="LiveItemIdentitySource"/> (public API only); offline tests inject a fake so
    /// no Assets.find ever runs without the game.
    /// </summary>
    internal interface IItemIdentitySource
    {
        bool TryResolve(ushort id, out ItemIdentity identity);
    }

    /// <summary>
    /// Installed until the plugin replaces it. Returns "unstamped" with a reason instead of
    /// guessing, so an early Item construction is still counted and still explainable.
    /// </summary>
    internal sealed class NullItemIdentitySource : IItemIdentitySource
    {
        internal static readonly NullItemIdentitySource Instance = new NullItemIdentitySource();

        public bool TryResolve(ushort id, out ItemIdentity identity)
        {
            identity = ItemIdentity.Unstamped(EAssetType.ITEM, id, "unstamped", "no live identity source is installed");
            return false;
        }
    }
}
