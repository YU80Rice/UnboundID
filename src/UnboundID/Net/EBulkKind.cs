namespace UnboundID.Net
{
    /// <summary>
    /// Which of the two batch carriers a bulk scope belongs to.
    ///
    /// Kept in its own file and in the <c>UnboundID.Net</c> namespace on purpose: both
    /// <see cref="WireIdentityIntake"/> (namespace <c>UnboundID.Net</c>) and the Harmony patch classes in
    /// <c>UnboundID.Patches</c> have to name it, so putting it inside either one would drag the other across a
    /// namespace boundary for a two-value enum.
    ///
    /// The values are part of the wire-frame reasoning, not of any serialized payload: the reader picks the
    /// body walker from the kind (7 inventory pages versus the single storaging array), so the numbers are
    /// only ever compared in-process.
    /// </summary>
    internal enum EBulkKind
    {
        /// <summary><c>PlayerInventory.SendInventory_Write</c> / <c>ReceiveInventory</c> - pages 0..6.</summary>
        Inventory = 0,

        /// <summary><c>PlayerInventory.SendStoraging_Write</c> / <c>ReceiveStoraging</c> - the single page 7.</summary>
        Storaging = 1
    }
}
