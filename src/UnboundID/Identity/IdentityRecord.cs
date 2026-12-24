using System;
using SDG.Unturned;

namespace UnboundID.Identity
{
    /// <summary>
    /// Which of the fallback strategies produced a source key.
    /// Recorded per asset so the report can show how much the identity layer relies on
    /// reflection versus string parsing.
    /// </summary>
    internal enum SourceKeyMethod
    {
        Unknown = 0,
        /// <summary>Reflected Asset.origin.workshopFileId (Bundles/Asset.cs:47 + Bundles/AssetOrigin.cs:33).</summary>
        WorkshopFileId = 1,
        /// <summary>Numeric workshop id parsed out of Asset.GetOriginName() (Bundles/Asset.cs:91).</summary>
        OriginNameWorkshopId = 2,
        /// <summary>Origin name used verbatim as the source key.</summary>
        OriginNameLiteral = 3
    }

    /// <summary>
    /// Pure data snapshot of one registered asset identity.
    /// Deliberately holds no UnityEngine object so conflict classification and the self test
    /// can run without the game loop.
    /// </summary>
    internal sealed class IdentityRecord
    {
        public const string RuntimePath = "runtime";

        public EAssetType Type;
        public ushort Id;
        public Guid Guid;
        public string Name;
        public string AssetClassName;
        public string SourceKey;
        public string OriginName;
        /// <summary>Human-friendly package label derived from the origin root (e.g. 中国南方 / Arid).
        /// Derived display metadata, never part of the identity key and not persisted in aliases.dat.</summary>
        public string OriginDisplayName;
        public string RelativePath;
        public SourceKeyMethod SourceMethod;

        public bool IsRuntimeCreated
        {
            get { return RelativePath == RuntimePath; }
        }

        public string IdentityText
        {
            get { return SourceKey + " :: " + RelativePath; }
        }

        public string AssetIdText
        {
            get { return Type.ToString() + ":" + Id.ToString(); }
        }

        public override string ToString()
        {
            return AssetIdText + " [" + IdentityText + "] " + Name;
        }
    }
}
