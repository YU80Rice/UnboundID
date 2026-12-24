using SDG.Unturned;

namespace UnboundID.Identity
{
    /// <summary>
    /// The vanilla registration slot for an asset: EAssetType + 16 bit id.
    /// This is the key the original game uses, so two identities sharing one key
    /// are a collision the vanilla table cannot represent.
    /// The 50 item subclasses all report EAssetType.ITEM, so item ids collide globally.
    /// </summary>
    internal readonly struct AssetIdKey : System.IEquatable<AssetIdKey>
    {
        public readonly EAssetType Type;
        public readonly ushort Id;

        public AssetIdKey(EAssetType type, ushort id)
        {
            Type = type;
            Id = id;
        }

        public bool Equals(AssetIdKey other)
        {
            return Type == other.Type && Id == other.Id;
        }

        public override bool Equals(object obj)
        {
            return obj is AssetIdKey && Equals((AssetIdKey)obj);
        }

        public override int GetHashCode()
        {
            return ((int)Type * 397) ^ Id;
        }

        public override string ToString()
        {
            return Type.ToString() + ":" + Id.ToString();
        }

        public static int Compare(AssetIdKey a, AssetIdKey b)
        {
            int byType = ((int)a.Type).CompareTo((int)b.Type);
            if (byType != 0)
            {
                return byType;
            }
            return a.Id.CompareTo(b.Id);
        }
    }
}
