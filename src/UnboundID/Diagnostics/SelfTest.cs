using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using SDG.Unturned;
using UnboundID.Attribution;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;
using UnboundID.Serialization;

namespace UnboundID.Diagnostics
{
    internal sealed class SelfTestReport
    {
        public int Checks;
        public int Failures;
        public readonly List<string> Lines = new List<string>();
        public string LogPath = null;
        public string LogError = null;

        public bool Passed
        {
            get { return Failures == 0; }
        }

        public string Text
        {
            get { return string.Join("\n", Lines.ToArray()); }
        }
    }

    /// <summary>
    /// Pure logic verification. Builds synthetic identity records, so it exercises the real
    /// index and conflict classifier without loading any Unity object or touching the running game.
    /// Triggered by "unboundid selftest".
    /// </summary>
    internal static class SelfTest
    {
        public static SelfTestReport Run()
        {
            SelfTestReport report = new SelfTestReport();
            report.Lines.Add("UnboundID self test (synthetic identities; no Unity runtime involved)");

            ulong workshopId;
            Check(report, WorkshopIdParser.TryParse("Workshop File (2873395197)", out workshopId) && workshopId == 2873395197UL,
                "parse workshop id out of OriginNameWorkshopId format");
            Check(report, !WorkshopIdParser.TryParse("Workshop File (Legacy)", out workshopId),
                "reject non-numeric workshop origin name");
            Check(report, !WorkshopIdParser.TryParse("Map \"PEI\"", out workshopId),
                "reject map origin name without a workshop id");

            SourceKeyResult parsed = SourceKeyResolver.ResolveFromOriginName("Workshop File (42)");
            Check(report, parsed.SourceKey == "workshop:42" && parsed.Method == SourceKeyMethod.OriginNameWorkshopId,
                "fallback source key parses to workshop:42");

            SourceKeyResult literal = SourceKeyResolver.ResolveFromOriginName("Vanilla Built-in Assets");
            Check(report, literal.SourceKey == "origin:Vanilla Built-in Assets" && literal.Method == SourceKeyMethod.OriginNameLiteral,
                "non-workshop origin keeps its name as the source key");

            Check(report, IdentityCollector.RelativeTo(null, "E:/root") == IdentityRecord.RuntimePath,
                "empty absoluteOriginFilePath maps to runtime");

            Check(report, IdentityCollector.RelativeTo(@"E:\root\Items\A\a.dat", "E:/root") == "Items/A/a.dat",
                "relative path strips the origin root and normalizes slashes");

            Guid guidA = new Guid("11111111-1111-1111-1111-111111111111");
            Guid guidB = new Guid("22222222-2222-2222-2222-222222222222");
            Guid guidC = new Guid("33333333-3333-3333-3333-333333333333");
            Guid guidD = new Guid("44444444-4444-4444-4444-444444444444");
            Guid guidE = new Guid("55555555-5555-5555-5555-555555555555");

            List<IdentityRecord> records = new List<IdentityRecord>
            {
                Make(1000, guidA, "workshop:1", "Items/A/a.dat", "Alpha"),
                Make(1000, guidB, "workshop:2", "Items/B/b.dat", "Beta"),
                Make(2000, guidC, "workshop:1", "Items/A/dup1.dat", "DupOne"),
                Make(2000, guidC, "workshop:1", "Items/A/dup2.dat", "DupTwo"),
                Make(3000, guidD, "workshop:1", "Items/A/third.dat", "Third"),
                Make(4000, guidE, "origin:Vanilla Built-in Assets", IdentityRecord.RuntimePath, "RuntimeAsset")
            };

            IdentityIndex index = IdentityIndex.Build(records);
            ConflictReport conflicts = ConflictDetector.Detect(index);

            Check(report, index.AssetCount == 6, "index keeps all 6 identities (no duplicate is dropped)");
            Check(report, index.KeyCount == 4, "index collapses the 6 identities into 4 (type,id) keys");
            Check(report, index.SourceCount == 3, "index reports 3 distinct sources");

            Check(report, conflicts.CrossSource.Count == 1
                    && conflicts.CrossSource[0].Key.Type == EAssetType.ITEM
                    && conflicts.CrossSource[0].Key.Id == 1000
                    && conflicts.CrossSource[0].Members.Count == 2
                    && conflicts.CrossSource[0].DistinctSourceCount == 2,
                "cross-source conflict ITEM:1000 classified with both members");

            Check(report, conflicts.IntraSource.Count == 1
                    && conflicts.IntraSource[0].Key.Id == 2000
                    && conflicts.IntraSource[0].DistinctSourceCount == 1,
                "same-source duplicate ITEM:2000 classified separately");

            Check(report, conflicts.DuplicateGuids.Count == 1
                    && conflicts.DuplicateGuids[0].Guid == guidC
                    && conflicts.DuplicateGuids[0].Members.Count == 2,
                "duplicate GUID group reported once");

            Check(report, index.FindByGuid(guidC, 8).Count == 2, "GUID lookup finds both aliases");
            Check(report, index.FindByGuid(guidA, 8).Count == 1, "GUID lookup does not merge unrelated assets");

            List<IdentityRecord> reversed = new List<IdentityRecord>(records);
            reversed.Reverse();
            IdentityIndex reversedIndex = IdentityIndex.Build(reversed);
            Check(report, Signature(index) == Signature(reversedIndex),
                "key order and member order are identical for forward and reversed input (load-order independence)");

            Check(report, index.SortedKeys.Count > 0 && index.SortedKeys[0].Type == EAssetType.ITEM && index.SortedKeys[0].Id == 1000,
                "sorted keys start with ITEM:1000");

            Check(report, conflicts.ScannedKeys == index.KeyCount && conflicts.ScannedRecords == index.AssetCount,
                "conflict scan covers every key and every record");

            report.Lines.Add("-- context aware resolution (P2-1, synthetic candidates) --");

            List<IdentityRecord> resolveRecords = new List<IdentityRecord>
            {
                Make(9100, ResolveGuid(9100), "workshop:1", "Items/Res/unique.dat", "ResolveUnique"),
                Make(9200, ResolveGuid(9200), "workshop:1", "Items/Res/self.dat", "ResolveSelf"),
                Make(9200, ResolveGuid(9201), "workshop:2", "Items/Res/other.dat", "ResolveOther"),
                Make(9300, ResolveGuid(9300), "workshop:1", "Items/Res/dup1.dat", "ResolveDupOne"),
                Make(9300, ResolveGuid(9301), "workshop:1", "Items/Res/dup2.dat", "ResolveDupTwo"),
                Make(9300, ResolveGuid(9302), "workshop:2", "Items/Res/dup3.dat", "ResolveDupThree"),
                Make(9400, ResolveGuid(9400), "workshop:1", "Items/Res/dep1.dat", "ResolveDepOne"),
                Make(9400, ResolveGuid(9401), "workshop:2", "Items/Res/dep2.dat", "ResolveDepTwo"),
                Make(9400, ResolveGuid(9402), "workshop:3", "Items/Res/dep3.dat", "ResolveDepThree"),
                Make(9500, ResolveGuid(9500), "workshop:1", "Items/Res/prec1.dat", "ResolvePrecedenceSelf"),
                Make(9500, ResolveGuid(9501), "workshop:2", "Items/Res/prec2.dat", "ResolvePrecedenceDep")
            };
            IdentityIndex resolveIndex = IdentityIndex.Build(resolveRecords);

            ResolutionResult notFound = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9999, ResolveContextFor("workshop:1", null));
            Check(report, notFound.Kind == ResolutionKind.NotFound && notFound.Resolved == null
                    && notFound.Candidates.Count == 0 && !notFound.IsConfirmed,
                "resolve: unknown (type,id) is NotFound, never a guess");

            ResolutionResult unique = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9100, ResolveContextFor("workshop:1", null));
            Check(report, unique.Kind == ResolutionKind.Unique && unique.IsConfirmed && unique.Resolved != null
                    && unique.Resolved.RelativePath == "Items/Res/unique.dat",
                "resolve: a single candidate is Unique");

            ResolutionResult sameSource = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9200, ResolveContextFor("workshop:1", null));
            Check(report, sameSource.Kind == ResolutionKind.SameSource && sameSource.IsConfirmed && sameSource.Resolved != null
                    && sameSource.Resolved.SourceKey == "workshop:1" && sameSource.Candidates.Count == 2,
                "resolve: the caller's own source wins (SameSource)");

            ResolutionResult sameSourceAmbiguous = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9300, ResolveContextFor("workshop:1", null));
            Check(report, sameSourceAmbiguous.Kind == ResolutionKind.Ambiguous && sameSourceAmbiguous.Resolved == null
                    && sameSourceAmbiguous.Candidates.Count == 3 && sameSourceAmbiguous.Reason != null
                    && sameSourceAmbiguous.Reason.IndexOf("同来源内又有 2 个候选", StringComparison.Ordinal) >= 0,
                "resolve: two same-source candidates stay Ambiguous without a pick");

            FakeDependencyProvider dependency = new FakeDependencyProvider("workshop:9", new string[] { "workshop:2" });
            ResolutionResult dependencyHit = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9400, ResolveContextFor("workshop:9", dependency));
            Check(report, dependencyHit.Kind == ResolutionKind.Dependency && dependencyHit.IsConfirmed
                    && dependencyHit.Resolved != null && dependencyHit.Resolved.SourceKey == "workshop:2",
                "resolve: a single dependency source hit resolves as Dependency");

            FakeDependencyProvider emptyDependencies = new FakeDependencyProvider("workshop:9", new string[0]);
            ResolutionResult noSignal = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9400, ResolveContextFor("workshop:9", emptyDependencies));
            Check(report, noSignal.Kind == ResolutionKind.Ambiguous && noSignal.Resolved == null
                    && noSignal.Candidates.Count == 3
                    && noSignal.Candidates[0].SourceKey == "workshop:1"
                    && noSignal.Candidates[2].SourceKey == "workshop:3",
                "resolve: no signal keeps Ambiguous with the complete comparer-ordered candidates");

            FakeDependencyProvider precedenceDependencies = new FakeDependencyProvider("workshop:1", new string[] { "workshop:2" });
            ResolutionResult precedence = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9500, ResolveContextFor("workshop:1", precedenceDependencies));
            Check(report, precedence.Kind == ResolutionKind.SameSource && precedence.Resolved != null
                    && precedence.Resolved.SourceKey == "workshop:1",
                "resolve: same-source is evaluated before dependency");

            ResolutionResult nullContext = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9200, null);
            Check(report, nullContext.Kind == ResolutionKind.Ambiguous && nullContext.Resolved == null
                    && nullContext.Candidates.Count == 2 && nullContext.Reason != null
                    && nullContext.Reason.IndexOf("no caller source", StringComparison.Ordinal) >= 0,
                "resolve: a null context degrades to Ambiguous instead of throwing");

            FakeDependencyProvider brokenDependency = new FakeDependencyProvider("workshop:9", new string[0]);
            brokenDependency.Throws = true;
            ResolutionResult dependencyFailure = ContextResolver.Resolve(resolveIndex, EAssetType.ITEM, 9400, ResolveContextFor("workshop:9", brokenDependency));
            Check(report, dependencyFailure.Kind == ResolutionKind.Ambiguous && dependencyFailure.Candidates.Count == 3
                    && dependencyFailure.Reason != null
                    && dependencyFailure.Reason.IndexOf("fake dependency failure", StringComparison.Ordinal) >= 0,
                "resolve: a throwing dependency provider is reported in Reason (Ambiguous, candidates kept)");

            ResolutionResult noIndex = ContextResolver.Resolve(null, EAssetType.ITEM, 1000, null);
            Check(report, noIndex.Kind == ResolutionKind.NotFound && noIndex.Resolved == null && !noIndex.IsConfirmed,
                "resolve: a null index returns NotFound instead of throwing");

            report.Lines.Add("-- live-win attribution (P2-2, synthetic facts; no Unity runtime) --");

            List<IdentityRecord> attributionRecords = new List<IdentityRecord>();
            // 9600: both candidates still sit at the recorded path, the probe reports one of them exactly.
            attributionRecords.Add(Make(9600, ResolveGuid(960), "workshop:1", "Bundles/Items/a.dat", "Alpha item"));
            attributionRecords.Add(Make(9600, ResolveGuid(961), "workshop:3", "Bundles/Items/b.dat", "Beta item"));
            // 9700: the author moved the file, so only the GUID still identifies the live candidate.
            attributionRecords.Add(Make(9700, ResolveGuid(970), "workshop:1", "Bundles/Items/c.dat", "Gamma item"));
            attributionRecords.Add(Make(9700, ResolveGuid(971), "workshop:3", "Bundles/Items/d.dat", "Delta item"));
            // 9800: path, source and GUID all miss, but the display name stays unique.
            attributionRecords.Add(Make(9800, ResolveGuid(980), "workshop:1", "Bundles/Items/e.dat", "Epsilon item"));
            attributionRecords.Add(Make(9800, ResolveGuid(981), "workshop:3", "Bundles/Items/f.dat", "Zeta item"));
            // 9900: nothing matches at any level; the resolver must stay silent.
            attributionRecords.Add(Make(9900, ResolveGuid(990), "workshop:1", "Bundles/Items/g.dat", "Eta item"));
            attributionRecords.Add(Make(9900, ResolveGuid(991), "workshop:3", "Bundles/Items/h.dat", "Theta item"));
            // 9910: the probe reports that the game serves no asset for this key at all.
            attributionRecords.Add(Make(9910, ResolveGuid(9915), "workshop:1", "Bundles/Items/i.dat", "Iota item"));
            attributionRecords.Add(Make(9910, ResolveGuid(9916), "workshop:3", "Bundles/Items/j.dat", "Kappa item"));
            // 9920: the probe throws for this key only.
            attributionRecords.Add(Make(9920, ResolveGuid(9925), "workshop:1", "Bundles/Items/k.dat", "Lambda item"));
            attributionRecords.Add(Make(9920, ResolveGuid(9926), "workshop:3", "Bundles/Items/l.dat", "Mu item"));
            // 9930: two candidates of one source share a relative path, so the path level is ambiguous.
            attributionRecords.Add(Make(9930, ResolveGuid(993), "workshop:1", "Bundles/Items/shared.dat", "Shared one"));
            attributionRecords.Add(Make(9930, ResolveGuid(994), "workshop:1", "Bundles/Items/shared.dat", "Shared two"));
            attributionRecords.Add(Make(9930, ResolveGuid(995), "workshop:3", "Bundles/Items/other.dat", "Other item"));
            // 9940: three sources, the live one sits in the middle of the comparer order.
            attributionRecords.Add(Make(9940, ResolveGuid(996), "workshop:1", "Bundles/Items/m.dat", "Nu item"));
            attributionRecords.Add(Make(9940, ResolveGuid(997), "workshop:3", "Bundles/Items/n.dat", "Xi item"));
            attributionRecords.Add(Make(9940, ResolveGuid(998), "workshop:9", "Bundles/Items/o.dat", "Omicron item"));
            // 9950: one candidate carries no GUID at all while the probe reports an unrelated non-empty GUID.
            // An empty candidate GUID must never be treated as matching a real probe GUID.
            attributionRecords.Add(Make(9950, Guid.Empty, "workshop:1", "Bundles/Items/p.dat", "Pi item"));
            attributionRecords.Add(Make(9950, ResolveGuid(999), "workshop:3", "Bundles/Items/q.dat", "Rho item"));

            IdentityIndex attributionIndex = IdentityIndex.Build(attributionRecords);
            ConflictReport attributionConflicts = ConflictDetector.Detect(attributionIndex);

            FakeLiveProbe liveProbe = new FakeLiveProbe();
            liveProbe.Set(9600, true, Guid.Empty, string.Empty, "workshop:1", "Bundles/Items/a.dat");
            liveProbe.Set(9700, true, ResolveGuid(971), string.Empty, "workshop:9", "Bundles/Items/moved.dat");
            liveProbe.Set(9800, true, Guid.Empty, "Zeta item", "workshop:9", "Bundles/Items/moved.dat");
            liveProbe.Set(9900, true, Guid.Empty, "No such item", "workshop:9", "Bundles/Items/moved.dat");
            liveProbe.Set(9910, false, Guid.Empty, string.Empty, string.Empty, string.Empty);
            liveProbe.Set(9920, true, Guid.Empty, string.Empty, "workshop:1", "Bundles/Items/k.dat");
            liveProbe.Set(9930, true, Guid.Empty, string.Empty, "workshop:1", "Bundles/Items/shared.dat");
            liveProbe.Set(9940, true, Guid.Empty, string.Empty, "workshop:3", "Bundles/Items/n.dat");
            liveProbe.Set(9950, true, ResolveGuid(1000), "No such item", "workshop:9", "Bundles/Items/moved.dat");

            AttributionReport attribution = ConflictAttribution.Attribute(attributionIndex, attributionConflicts, liveProbe.Probe);

            GroupAttribution pathAttribution = AttributionFor(attribution, 9600);
            Check(report, pathAttribution != null && pathAttribution.Identified
                    && pathAttribution.LiveWinner.SourceKey == "workshop:1"
                    && pathAttribution.Shadowed.Count == 1
                    && pathAttribution.Shadowed[0].SourceKey == "workshop:3"
                    && pathAttribution.Reason != null
                    && pathAttribution.Reason.IndexOf("来源 + 相对路径", StringComparison.Ordinal) >= 0,
                "attribution: a source+path hit picks the live candidate and shadows the other");

            GroupAttribution guidAttribution = AttributionFor(attribution, 9700);
            Check(report, guidAttribution != null && guidAttribution.Identified
                    && guidAttribution.LiveWinner.SourceKey == "workshop:3"
                    && guidAttribution.Reason != null
                    && guidAttribution.Reason.IndexOf("命中 GUID", StringComparison.Ordinal) >= 0,
                "attribution: GUID hit still resolves after the author moved the file");

            GroupAttribution nameAttribution = AttributionFor(attribution, 9800);
            Check(report, nameAttribution != null && nameAttribution.Identified
                    && nameAttribution.LiveWinner.SourceKey == "workshop:3"
                    && nameAttribution.Reason != null
                    && nameAttribution.Reason.IndexOf("命中显示名", StringComparison.Ordinal) >= 0,
                "attribution: a unique display name resolves when path, source and GUID all miss");

            GroupAttribution unknownAttribution = AttributionFor(attribution, 9900);
            Check(report, unknownAttribution != null && !unknownAttribution.Identified
                    && unknownAttribution.LiveWinner == null
                    && unknownAttribution.Candidates.Count == 2
                    && unknownAttribution.Shadowed.Count == 0
                    && unknownAttribution.Reason != null
                    && unknownAttribution.Reason.IndexOf("无法区分", StringComparison.Ordinal) >= 0,
                "attribution: no matching signal keeps the group Unknown with every candidate");

            GroupAttribution missingAttribution = AttributionFor(attribution, 9910);
            Check(report, missingAttribution != null && !missingAttribution.Identified
                    && missingAttribution.ProbeMissing
                    && attribution.ProbeMissing == 1
                    && missingAttribution.Reason != null
                    && missingAttribution.Reason.IndexOf("没有找到", StringComparison.Ordinal) >= 0,
                "attribution: a probe that finds no asset is Unknown and counted as probe missing");

            GroupAttribution sharedPathAttribution = AttributionFor(attribution, 9930);
            Check(report, sharedPathAttribution != null && !sharedPathAttribution.Identified
                    && sharedPathAttribution.Candidates.Count == 3
                    && sharedPathAttribution.Reason != null
                    && sharedPathAttribution.Reason.IndexOf("共享同一「来源 + 相对路径」", StringComparison.Ordinal) >= 0,
                "attribution: two candidates sharing one source+path stay Unknown instead of guessing");

            GroupAttribution orderedAttribution = AttributionFor(attribution, 9940);
            Check(report, orderedAttribution != null && orderedAttribution.Identified
                    && orderedAttribution.LiveWinner.SourceKey == "workshop:3"
                    && orderedAttribution.Shadowed.Count == 2
                    && orderedAttribution.Shadowed[0].SourceKey == "workshop:1"
                    && orderedAttribution.Shadowed[1].SourceKey == "workshop:9",
                "attribution: shadowed excludes the winner and keeps the index order");

            GroupAttribution emptyGuidAttribution = AttributionFor(attribution, 9950);
            Check(report, emptyGuidAttribution != null && !emptyGuidAttribution.Identified
                    && emptyGuidAttribution.LiveWinner == null
                    && emptyGuidAttribution.Candidates.Count == 2
                    && emptyGuidAttribution.Candidates[0].Guid == Guid.Empty
                    && emptyGuidAttribution.Shadowed.Count == 0
                    && emptyGuidAttribution.Reason != null
                    && emptyGuidAttribution.Reason.IndexOf("命中 GUID", StringComparison.Ordinal) < 0
                    && emptyGuidAttribution.Reason.IndexOf("无法区分", StringComparison.Ordinal) >= 0,
                "attribution: an empty candidate GUID never matches a probe GUID");

            Check(report, attribution.GroupsExamined == attributionConflicts.CrossSource.Count && attributionConflicts.CrossSource.Count == 9,
                "attribution: exactly one result per cross-source group, no more and no less");

            FakeLiveProbe throwingProbe = new FakeLiveProbe();
            throwingProbe.Throws = true;
            throwingProbe.ThrowForId = 9920;
            AttributionReport brokenAttribution = ConflictAttribution.Attribute(attributionIndex, attributionConflicts, throwingProbe.Probe);
            GroupAttribution brokenAttributionGroup = AttributionFor(brokenAttribution, 9920);
            GroupAttribution survivorAttribution = AttributionFor(brokenAttribution, 9600);
            Check(report, brokenAttributionGroup != null && !brokenAttributionGroup.Identified
                    && brokenAttributionGroup.Reason != null
                    && brokenAttributionGroup.Reason.IndexOf("live probe 抛出异常", StringComparison.Ordinal) >= 0
                    && brokenAttributionGroup.Reason.IndexOf("fake live probe failure", StringComparison.Ordinal) >= 0
                    && survivorAttribution != null && !survivorAttribution.Identified
                    && survivorAttribution.Reason != null
                    && survivorAttribution.Reason.IndexOf("没有找到", StringComparison.Ordinal) >= 0
                    && brokenAttribution.GroupsExamined == attributionConflicts.CrossSource.Count,
                "attribution: one throwing probe fails that group only while the run completes");

            AttributionReport offlineAttribution = ConflictAttribution.Attribute(attributionIndex, attributionConflicts, null);
            Check(report, offlineAttribution.GroupsExamined == attributionConflicts.CrossSource.Count
                    && offlineAttribution.LiveIdentified == 0
                    && AllReasonsContain(offlineAttribution, "没有 live probe"),
                "attribution: a null probe leaves every group Unknown with a reason (offline run)");

            report.Lines.Add("-- item birth identity (P3-a, synthetic) --");

            // Item has no Unity base class and no static constructor, so an uninitialized instance is
            // a safe ConditionalWeakTable key. Its members are never read: the side table only uses
            // the reference identity of the key.
            Item firstItem = (Item)FormatterServices.GetUninitializedObject(typeof(Item));
            Item secondItem = (Item)FormatterServices.GetUninitializedObject(typeof(Item));
            Item thirdItem = (Item)FormatterServices.GetUninitializedObject(typeof(Item));

            bool[] expectedTerminal = new bool[] { false, false, true, false, true, true, true };
            bool terminalFlagsOk = ItemForm.Count == expectedTerminal.Length;
            bool namesOk = true;
            for (int form = 0; form < ItemForm.Count; form++)
            {
                if (ItemForm.IsTerminal(form) != expectedTerminal[form] || ItemForm.Name(form) == "unknown")
                {
                    terminalFlagsOk = false;
                    namesOk = false;
                }
            }

            Check(report, terminalFlagsOk && namesOk && ItemForm.Name(0) == "ushort,bool" && ItemForm.Name(6) == "ushort,byte,byte,byte[]",
                "items: the seven constructor shapes classify terminal/forwarding exactly");

            bool channelFlagsOk = true;
            for (int form = 0; form < ItemForm.Count; form++)
            {
                bool expectedAsset = form == ItemForm.AssetAndOrigin;
                bool expectedByte = form == ItemForm.IdAmountQualityState;
                if (ItemForm.IsAssetChannel(form) != expectedAsset || ItemForm.IsByteChannel(form) != expectedByte)
                {
                    channelFlagsOk = false;
                }
            }

            Check(report, channelFlagsOk && ItemForm.IsAssetChannel(ItemForm.AssetAndOrigin) && ItemForm.IsByteChannel(ItemForm.IdAmountQualityState),
                "items: only the asset and byte shapes count as identity channels");

            // The self test is a manual diagnostic command, so it may reset the live counters; the
            // configured identity source is saved and restored so the plugin keeps working afterwards.
            IItemIdentitySource savedSource = ItemIdentityTable.Source;
            FakeItemIdentitySource fakeSource = new FakeItemIdentitySource();
            ItemIdentityTable.Reset();
            ItemIdentityTable.Source = fakeSource;

            ItemIdentity firstStamp = ItemIdentityTable.Stamp(firstItem, 7001);
            ItemIdentity secondStamp = ItemIdentityTable.Stamp(firstItem, 7001);
            Check(report, firstStamp != null && firstStamp.Stamped && ReferenceEquals(firstStamp, secondStamp)
                    && firstStamp.SourceKey == fakeSource.SourceKey
                    && firstStamp.RelativePath == fakeSource.RelativePath,
                "items: stamping is idempotent and returns the first identity object");

            ItemIdentityTable.Reset();
            ItemIdentityTable.Source = NullItemIdentitySource.Instance;
            ItemIdentity failedStamp = ItemIdentityTable.Stamp(secondItem, 7002);
            ItemIdentity retriedStamp = ItemIdentityTable.Stamp(secondItem, 7002);
            Check(report, failedStamp != null && !failedStamp.Stamped && !string.IsNullOrEmpty(failedStamp.Reason)
                    && ReferenceEquals(failedStamp, retriedStamp) && !retriedStamp.Stamped,
                "items: a failed resolution is stored once and never upgraded later");

            ItemIdentityTable.Reset();
            ItemIdentityTable.Source = fakeSource;
            ItemIdentityTable.Stamp(firstItem, 7003);
            ItemIdentityTable.Stamp(secondItem, 7004);
            ItemIdentityTable.Source = NullItemIdentitySource.Instance;
            ItemIdentityTable.Stamp(thirdItem, 7005);
            Check(report, ItemIdentityTable.Stamped == 2 && ItemIdentityTable.Unstamped == 1
                    && ItemIdentityTable.Total == 3
                    && ItemIdentityTable.Stamped + ItemIdentityTable.Unstamped == ItemIdentityTable.Total
                    && ItemIdentityTable.Conflicted <= ItemIdentityTable.Stamped,
                "items: stamped plus unstamped always equals total, conflicted never exceeds stamped");

            ItemIdentityTable.Reset();
            Check(report, ItemIdentityTable.Stamped == 0 && ItemIdentityTable.Unstamped == 0
                    && ItemIdentityTable.Total == 0 && ItemIdentityTable.Conflicted == 0
                    && ItemIdentityTable.LiveEntries == 0,
                "items: reset clears the side table counters and live entries");

            ItemConstructionMonitor.Reset();
            ItemIdentityTable.Reset();
            ItemIdentityTable.Source = fakeSource;
            ItemConstructionMonitor.OnConstructed(secondItem, 7100, ItemForm.IdAmountQuality);
            ItemConstructionMonitor.OnConstructed(secondItem, 7100, ItemForm.IdAndFull);
            ItemCarrierStats chainStats = ItemConstructionMonitor.Snapshot(false);
            Check(report, chainStats.Births == 1
                    && chainStats.FormCount(ItemForm.IdAndFull) == 1
                    && chainStats.FormCount(ItemForm.IdAmountQuality) == 0
                    && ItemIdentityTable.Stamped == 1,
                "items: a forwarding hop after the terminal birth records the chain once");

            ItemConstructionMonitor.OnConstructed(null, 7200, ItemForm.IdAndFull);
            ItemCarrierStats nullItemStats = ItemConstructionMonitor.Snapshot(true);
            Check(report, nullItemStats.Births == 1 && nullItemStats.LastError.Length == 0,
                "items: a null Item is ignored by the observer without throwing");

            ItemIdentityTable.Reset();
            ItemConstructionMonitor.Reset();
            ItemIdentityTable.Source = fakeSource;
            fakeSource.ConflictIds = new ushort[] { 7301 };
            ItemIdentity conflictStamp = ItemIdentityTable.Stamp(firstItem, 7301);
            ItemIdentity plainStamp = ItemIdentityTable.Stamp(secondItem, 7302);
            Check(report, conflictStamp != null && conflictStamp.InConflictGroup
                    && conflictStamp.Describe().IndexOf("conflict-id", StringComparison.Ordinal) >= 0
                    && plainStamp != null && !plainStamp.InConflictGroup
                    && plainStamp.Describe().IndexOf("conflict-id", StringComparison.Ordinal) < 0
                    && ItemIdentityTable.Conflicted == 1 && ItemIdentityTable.Stamped == 2,
                "items: only a conflict-group id is flagged and counted as conflict-id");

            ItemConstructionMonitor.Reset();
            ItemIdentityTable.Reset();
            ItemConstructionMonitor.OnConstructed(firstItem, 7301, ItemForm.IdAmountQualityState);
            ItemCarrierStats conflictByte = ItemConstructionMonitor.Snapshot(true);
            ItemConstructionMonitor.Reset();
            ItemIdentityTable.Reset();
            ItemConstructionMonitor.OnConstructed(secondItem, 7302, ItemForm.IdAmountQualityState);
            ItemCarrierStats plainByte = ItemConstructionMonitor.Snapshot(true);
            Check(report, conflictByte.ByteChannel == 1 && conflictByte.ByteChannelConflicted == 1
                    && plainByte.ByteChannel == 1 && plainByte.ByteChannelConflicted == 0,
                "items: a byte-channel birth is re-resolved only for a conflict id");

            ItemCarrierStats emptyStats = new ItemCarrierStats();
            bool emptyShareOk = emptyStats.PercentByteChannel() == "0.0";
            emptyStats.AssetChannel = 3;
            emptyStats.ByteChannel = 1;
            Check(report, emptyShareOk && emptyStats.PercentByteChannel() == "25.0",
                "items: the byte-channel share is a stable 0.0 when no identity channel ran");

            RunP4SaveRoundTripChecks(report);

            ItemIdentityTable.Reset();
            ItemConstructionMonitor.Reset();
            ItemIdentityTable.Source = savedSource;

            report.Lines.Add("Checks: " + report.Checks + ", failures: " + report.Failures);
            report.Lines.Add(report.Passed ? "RESULT: PASS" : "RESULT: FAIL");
            return report;
        }

        private static void RunP4SaveRoundTripChecks(SelfTestReport report)
        {
            report.Lines.Add("-- save-style identity round-trip (P4 minimal closed loop, synthetic known-identity pass-through) --");

            const ushort conflictItemId = 7101;
            Guid guidTargetA = new Guid("aaaaaaaa-1111-4000-8000-000000007101");
            Guid guidTargetB = new Guid("bbbbbbbb-2222-4000-8000-000000007101");
            Guid guidTargetC = new Guid("cccccccc-9999-4000-8000-000000007101");

            IdentityRecord recordA = Make(conflictItemId, guidTargetA, "workshop:1111", "Items/TargetA/carbine.dat", "TargetA Carbine");
            IdentityRecord recordB = Make(conflictItemId, guidTargetB, "workshop:2222", "Items/TargetB/bandage.dat", "TargetB Bandage");

            List<IdentityRecord> targetRecords = new List<IdentityRecord> { recordA, recordB };
            IdentityIndex targetIndex = IdentityIndex.Build(targetRecords);
            ConflictReport targetConflicts = ConflictDetector.Detect(targetIndex);
            AssetIdKey conflictKey = new AssetIdKey(EAssetType.ITEM, conflictItemId);

            Check(report, targetIndex.IsCrossSourceConflict(conflictKey)
                    && targetConflicts.CrossSource.Count == 1
                    && targetConflicts.CrossSource[0].Key.Equals(conflictKey)
                    && targetConflicts.CrossSource[0].Members.Count == 2
                    && recordA.SourceKey != recordB.SourceKey
                    && recordA.RelativePath != recordB.RelativePath
                    && recordA.Guid != recordB.Guid,
                "p4: synthetic conflict target puts ITEM:7101 from workshop:1111 and workshop:2222 in one conflict group");

            ItemIdentityTable.Reset();
            ItemConstructionMonitor.Reset();
            ItemIdentityTable.Source = NullItemIdentitySource.Instance;

            byte[] stateA = new byte[] { 0x11, 0x22, 0x33 };
            byte[] stateB = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
            Item itemA = new Item(conflictItemId, 2, 90, stateA);
            Item itemB = new Item(conflictItemId, 5, 45, stateB);

            ItemIdentity knownA = ItemIdentity.FromRecord(recordA, true, "known-synthetic", "synthetic target A");
            ItemIdentity knownB = ItemIdentity.FromRecord(recordB, true, "known-synthetic", "synthetic target B");
            ItemIdentity stampedA = ItemIdentityTable.Stamp(itemA, knownA);
            ItemIdentity stampedB = ItemIdentityTable.Stamp(itemB, knownB);
            ItemIdentity stampedAgainA = ItemIdentityTable.Stamp(itemA, knownB);

            Check(report, ReferenceEquals(stampedA, stampedAgainA)
                    && stampedA.SourceKey == "workshop:1111"
                    && stampedB.SourceKey == "workshop:2222",
                "p4: direct full-identity stamping preserves idempotency");

            byte[] payloadA = ItemSaveCodec.EncodeSingleItem(itemA);
            byte[] payloadB = ItemSaveCodec.EncodeSingleItem(itemB);

            // Reset side table before decoding to prove nothing leaks from encode-side instances.
            ItemIdentityTable.Reset();
            SaveDecodeResult decodedSingleA = ItemSaveCodec.DecodeSaveBlock(payloadA, targetIndex);
            SaveDecodeResult decodedSingleB = ItemSaveCodec.DecodeSaveBlock(payloadB, targetIndex);

            ItemIdentity outIdentityA = null;
            ItemIdentity outIdentityB = null;
            bool gotA = decodedSingleA.Slots.Count == 1 && ItemIdentityTable.TryGet(decodedSingleA.Slots[0].Item, out outIdentityA);
            bool gotB = decodedSingleB.Slots.Count == 1 && ItemIdentityTable.TryGet(decodedSingleB.Slots[0].Item, out outIdentityB);

            Check(report, gotA && gotB
                    && decodedSingleA.HasIdentityTrailer && decodedSingleA.TrailerStatus == "ok"
                    && decodedSingleB.HasIdentityTrailer && decodedSingleB.TrailerStatus == "ok"
                    && MatchesExpectedIdentity(outIdentityA, recordA, true)
                    && MatchesExpectedIdentity(outIdentityB, recordB, true)
                    && outIdentityA.SourceKey != outIdentityB.SourceKey
                    && outIdentityA.RelativePath != outIdentityB.RelativePath
                    && outIdentityA.Guid != outIdentityB.Guid
                    && outIdentityA.Name != outIdentityB.Name
                    && BytesEqual(decodedSingleA.Slots[0].Item.state, stateA)
                    && BytesEqual(decodedSingleB.Slots[0].Item.state, stateB),
                "p4: two same-id items from workshop:1111 and workshop:2222 round-trip to distinct exact identities");

            // Combined multi-item save block + load-order independence.
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(itemA, knownA);
            ItemIdentityTable.Stamp(itemB, knownB);
            List<SaveItemSlot> combinedInput = new List<SaveItemSlot>
            {
                new SaveItemSlot(1, 2, 0, itemA),
                new SaveItemSlot(4, 1, 3, itemB)
            };
            byte[] combinedPayload = ItemSaveCodec.EncodeSaveBlock(8, 4, combinedInput);

            List<IdentityRecord> reversedTarget = new List<IdentityRecord> { recordB, recordA };
            IdentityIndex reversedTargetIndex = IdentityIndex.Build(reversedTarget);

            ItemIdentityTable.Reset();
            SaveDecodeResult forwardCombined = ItemSaveCodec.DecodeSaveBlock(combinedPayload, targetIndex);
            SaveDecodeResult reversedCombined = ItemSaveCodec.DecodeSaveBlock(combinedPayload, reversedTargetIndex);

            Check(report, forwardCombined.Slots.Count == 2 && reversedCombined.Slots.Count == 2
                    && MatchesExpectedIdentity(forwardCombined.Slots[0].Identity, recordA, true)
                    && MatchesExpectedIdentity(forwardCombined.Slots[1].Identity, recordB, true)
                    && MatchesExpectedIdentity(reversedCombined.Slots[0].Identity, recordA, true)
                    && MatchesExpectedIdentity(reversedCombined.Slots[1].Identity, recordB, true)
                    && forwardCombined.Slots[0].X == 1 && forwardCombined.Slots[0].Y == 2 && forwardCombined.Slots[0].Item.amount == 2 && forwardCombined.Slots[0].Item.quality == 90
                    && forwardCombined.Slots[1].X == 4 && forwardCombined.Slots[1].Y == 1 && forwardCombined.Slots[1].Rot == 3 && forwardCombined.Slots[1].Item.amount == 5 && forwardCombined.Slots[1].Item.quality == 45,
                "p4: combined multi-item save round-trip restores both identities identically regardless of index load order");

            // P3-a byte-channel hook compatibility: even if a live source would resolve 7101 to workshop:1111,
            // idempotency preserves workshop:2222 stamped by DecodeSaveBlock.
            FakeItemIdentitySource biasedSource = new FakeItemIdentitySource();
            biasedSource.SourceKey = "workshop:1111";
            biasedSource.RelativePath = "Items/TargetA/carbine.dat";
            ItemIdentityTable.Source = biasedSource;
            Item decodedItemB = forwardCombined.Slots[1].Item;
            ItemConstructionMonitor.OnConstructed(decodedItemB, decodedItemB.id, ItemForm.IdAmountQualityState);
            ItemConstructionMonitor.FlushPending();
            ItemIdentity afterObserverB;
            bool observerKeptB = ItemIdentityTable.TryGet(decodedItemB, out afterObserverB);
            ItemIdentityTable.Source = NullItemIdentitySource.Instance;
            Check(report, observerKeptB && MatchesExpectedIdentity(afterObserverB, recordB, true),
                "p4: byte-channel birth observer never overwrites decoded identity in side table");

            // A3 counterexample: genuine vanilla Block payload without UBID identity block.
            byte[] legacyState = new byte[] { 0x05, 0x06, 0x07, 0x08 };
            Block vanillaBlock = new Block();
            vanillaBlock.writeByte(ItemSaveCodec.VanillaInventorySaveVersion);
            vanillaBlock.writeByte(8);
            vanillaBlock.writeByte(4);
            vanillaBlock.writeByte(1);
            vanillaBlock.writeByte(2);
            vanillaBlock.writeByte(3);
            vanillaBlock.writeByte(1);
            vanillaBlock.writeUInt16(conflictItemId);
            vanillaBlock.writeByte(4);
            vanillaBlock.writeByte(65);
            vanillaBlock.writeByteArray(legacyState);
            int vanillaSize;
            byte[] vanillaRaw = vanillaBlock.getBytes(out vanillaSize);
            byte[] legacyPayload = new byte[vanillaSize];
            Buffer.BlockCopy(vanillaRaw, 0, legacyPayload, 0, vanillaSize);

            ItemIdentityTable.Reset();
            Item legacySourceItem = new Item(conflictItemId, 4, 65, legacyState);
            byte[] encodedLegacyViaCodec = ItemSaveCodec.EncodeSaveBlock(
                8, 4, new List<SaveItemSlot> { new SaveItemSlot(2, 3, 1, legacySourceItem) }, false);
            SaveDecodeResult legacyDecoded = ItemSaveCodec.DecodeSaveBlock(legacyPayload, targetIndex);
            ItemIdentity legacyOutIdentity = null;
            bool legacyHasEntry = legacyDecoded.Slots.Count == 1
                && ItemIdentityTable.TryGet(legacyDecoded.Slots[0].Item, out legacyOutIdentity);

            Check(report, BytesEqual(legacyPayload, encodedLegacyViaCodec)
                    && !legacyDecoded.HasIdentityTrailer
                    && legacyDecoded.TrailerStatus == "none"
                    && legacyHasEntry
                    && !legacyOutIdentity.Stamped
                    && legacyOutIdentity.Key.Equals(conflictKey)
                    && legacyOutIdentity.SourceKey.Length == 0
                    && legacyOutIdentity.RelativePath.Length == 0
                    && legacyOutIdentity.Guid == Guid.Empty
                    && legacyOutIdentity.Name.Length == 0
                    && legacyDecoded.Slots[0].Item.id == conflictItemId
                    && legacyDecoded.Slots[0].Item.amount == 4
                    && legacyDecoded.Slots[0].Item.quality == 65
                    && BytesEqual(legacyDecoded.Slots[0].Item.state, legacyState),
                "p4: legacy payload without identity block decodes as unstamped/unknown without guessing and preserves raw bytes");

            // Bottom lines 1 & 2: missing source is never guessed as a same-id sibling and preserves identity across re-save.
            IdentityRecord recordC = Make(conflictItemId, guidTargetC, "workshop:9999", "Items/ModC/flare.dat", "ModC Flare");
            byte[] stateC = new byte[] { 0x42, 0x99 };
            Item itemC = new Item(conflictItemId, 1, 100, stateC);
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(itemC, ItemIdentity.FromRecord(recordC, false, "known-synthetic", "missing mod seed"));
            byte[] missingModPayload = ItemSaveCodec.EncodeSingleItem(itemC);

            IdentityIndex onlyModAIndex = IdentityIndex.Build(new List<IdentityRecord> { recordA });
            ItemIdentityTable.Reset();
            SaveDecodeResult legacySingleCandidate = ItemSaveCodec.DecodeSaveBlock(legacyPayload, onlyModAIndex);
            Check(report, legacySingleCandidate.Slots.Count == 1
                    && !legacySingleCandidate.Slots[0].Identity.Stamped
                    && legacySingleCandidate.Slots[0].Identity.SourceKey.Length == 0
                    && BytesEqual(legacySingleCandidate.Slots[0].Item.state, legacyState),
                "p4: legacy payload without identity block stays unstamped even against a single-candidate index");

            ItemIdentityTable.Reset();
            SaveDecodeResult decodedWhileMissing = ItemSaveCodec.DecodeSaveBlock(missingModPayload, onlyModAIndex);
            bool missingPreserved = decodedWhileMissing.Slots.Count == 1
                && decodedWhileMissing.Slots[0].Identity != null
                && !decodedWhileMissing.Slots[0].Identity.Stamped
                && decodedWhileMissing.Slots[0].Identity.SourceKey == "workshop:9999"
                && decodedWhileMissing.Slots[0].Identity.RelativePath == "Items/ModC/flare.dat"
                && decodedWhileMissing.Slots[0].Identity.Guid == guidTargetC
                && decodedWhileMissing.Slots[0].Identity.Name == "ModC Flare"
                && BytesEqual(decodedWhileMissing.Slots[0].Item.state, stateC);

            byte[] resavedWhileMissing = ItemSaveCodec.EncodeSingleItem(decodedWhileMissing.Slots[0].Item);
            IdentityIndex restoredModCIndex = IdentityIndex.Build(new List<IdentityRecord> { recordA, recordC });
            ItemIdentityTable.Reset();
            SaveDecodeResult decodedAfterReinstall = ItemSaveCodec.DecodeSaveBlock(resavedWhileMissing, restoredModCIndex);

            Check(report, missingPreserved
                    && decodedAfterReinstall.Slots.Count == 1
                    && MatchesExpectedIdentity(decodedAfterReinstall.Slots[0].Identity, recordC, true),
                "p4: missing source never guesses same-id sibling and preserves original identity across re-save");

            // Bottom line 3: fault isolation inside a multi-item save block.
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(itemA, knownA);
            ItemIdentityTable.Stamp(itemB, knownB);
            ItemIdentityTable.Stamp(itemC, ItemIdentity.FromRecord(recordC, true, "known-synthetic", "synthetic target C"));
            IdentityIndex threeWayIndex = IdentityIndex.Build(new List<IdentityRecord> { recordA, recordB, recordC });
            byte[] threeItemPayload = ItemSaveCodec.EncodeSaveBlock(
                8, 4,
                new List<SaveItemSlot>
                {
                    new SaveItemSlot(0, 0, 0, itemA),
                    new SaveItemSlot(1, 0, 0, itemB),
                    new SaveItemSlot(2, 0, 0, itemC)
                });

            byte[] damagedMiddlePayload = CorruptSecondTrailerEntryFlags(threeItemPayload);
            ItemIdentityTable.Reset();
            SaveDecodeResult partialDecode = ItemSaveCodec.DecodeSaveBlock(damagedMiddlePayload, threeWayIndex);

            byte[] truncatedTailPayload = new byte[threeItemPayload.Length - 10];
            Buffer.BlockCopy(threeItemPayload, 0, truncatedTailPayload, 0, truncatedTailPayload.Length);
            ItemIdentityTable.Reset();
            SaveDecodeResult truncatedDecode = ItemSaveCodec.DecodeSaveBlock(truncatedTailPayload, threeWayIndex);

            Check(report, partialDecode.Slots.Count == 3
                    && partialDecode.TrailerStatus == "partial"
                    && MatchesExpectedIdentity(partialDecode.Slots[0].Identity, recordA, true)
                    && !partialDecode.Slots[1].Identity.Stamped
                    && BytesEqual(partialDecode.Slots[1].Item.state, stateB)
                    && MatchesExpectedIdentity(partialDecode.Slots[2].Identity, recordC, true)
                    && truncatedDecode.Slots.Count == 3
                    && truncatedDecode.TrailerStatus == "truncated"
                    && MatchesExpectedIdentity(truncatedDecode.Slots[0].Identity, recordA, true)
                    && BytesEqual(truncatedDecode.Slots[2].Item.state, stateC),
                "p4: corrupted or truncated trailer entries never fail the archive or drop neighboring items");

            // Intra-source duplicate disambiguation + moved-asset GUID recovery within the same source.
            Guid guidIntraTwo = new Guid("dddddddd-1111-4000-8000-000000007101");
            IdentityRecord recordIntraTwo = Make(conflictItemId, guidIntraTwo, "workshop:1111", "Items/TargetA/carbine_alt.dat", "TargetA Alt");
            IdentityIndex intraSourceIndex = IdentityIndex.Build(new List<IdentityRecord> { recordA, recordIntraTwo, recordB });
            Item intraItem = new Item(conflictItemId, 1, 100, new byte[] { 0x77 });
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(intraItem, ItemIdentity.FromRecord(recordIntraTwo, true, "known-synthetic", "intra two"));
            byte[] intraPayload = ItemSaveCodec.EncodeSingleItem(intraItem);
            ItemIdentityTable.Reset();
            SaveDecodeResult intraDecoded = ItemSaveCodec.DecodeSaveBlock(intraPayload, intraSourceIndex);

            IdentityRecord movedRecordA = Make(conflictItemId, guidTargetA, "workshop:1111", "Items/TargetA/moved/carbine.dat", "TargetA Carbine");
            IdentityIndex movedIndex = IdentityIndex.Build(new List<IdentityRecord> { movedRecordA, recordB });
            ItemIdentityTable.Reset();
            SaveDecodeResult movedDecoded = ItemSaveCodec.DecodeSaveBlock(payloadA, movedIndex);

            Check(report, intraDecoded.Slots.Count == 1
                    && MatchesExpectedIdentity(intraDecoded.Slots[0].Identity, recordIntraTwo, true)
                    && movedDecoded.Slots.Count == 1
                    && MatchesExpectedIdentity(movedDecoded.Slots[0].Identity, movedRecordA, true),
                "p4: intra-source duplicates disambiguate by path and same-source moved assets recover by GUID");

            RunP4HardeningChecks(report, conflictItemId, recordA, recordB, recordC, stateA, stateB, stateC, payloadA);
        }

        private static void RunP4HardeningChecks(
            SelfTestReport report,
            ushort conflictItemId,
            IdentityRecord recordA,
            IdentityRecord recordB,
            IdentityRecord recordC,
            byte[] stateA,
            byte[] stateB,
            byte[] stateC,
            byte[] payloadA)
        {
            IdentityIndex threeWayIndex = IdentityIndex.Build(new List<IdentityRecord> { recordA, recordB, recordC });
            Item itemA = new Item(conflictItemId, 2, 90, stateA);
            Item itemBUnstamped = new Item(conflictItemId, 5, 45, stateB);
            Item itemBConfirmed = new Item(conflictItemId, 5, 45, stateB);
            Item itemC = new Item(conflictItemId, 1, 100, stateC);
            ItemIdentity knownA = ItemIdentity.FromRecord(recordA, true, "known-synthetic", "target A");
            ItemIdentity knownB = ItemIdentity.FromRecord(recordB, true, "known-synthetic", "target B");
            ItemIdentity knownC = ItemIdentity.FromRecord(recordC, true, "known-synthetic", "target C");

            // T1: Mid-stream frame boundary shift (A's EntryLength swallows B's 2-byte zero-length header).
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(itemA, knownA);
            // Leave itemBUnstamped unstamped so slot 1 produces a zero-length (0x0000) entry.
            ItemIdentityTable.Stamp(itemC, knownC);
            byte[] t1SourcePayload = ItemSaveCodec.EncodeSaveBlock(
                8, 4,
                new List<SaveItemSlot>
                {
                    new SaveItemSlot(0, 0, 0, itemA),
                    new SaveItemSlot(1, 0, 0, itemBUnstamped),
                    new SaveItemSlot(2, 0, 0, itemC)
                });
            byte[] t1SwallowedPayload = InflateFirstEntryLengthByTwo(t1SourcePayload);
            ItemIdentityTable.Reset();
            SaveDecodeResult t1Result = ItemSaveCodec.DecodeSaveBlock(t1SwallowedPayload, threeWayIndex);
            Check(report, t1Result.Slots.Count == 3
                    && !t1Result.Slots[0].Identity.Stamped
                    && t1Result.Slots[0].Identity.RawEntryBytes != null
                    && t1Result.Slots[0].Identity.RawEntryBytes.Length > 0
                    && !t1Result.Slots[1].Identity.Stamped
                    && t1Result.Slots[1].Identity.SourceKey.Length == 0
                    && BytesEqual(t1Result.Slots[1].Item.state, stateB)
                    && MatchesExpectedIdentity(t1Result.Slots[2].Identity, recordC, true),
                "p4-T1: frame boundary shift into zero-length slot B never spoofs slot B with slot C identity");

            // T2: Entry count mismatches (fewer entries than slots, extra entries beyond slots, and huge bogus count).
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(itemA, knownA);
            ItemIdentityTable.Stamp(itemBConfirmed, knownB);
            ItemIdentityTable.Stamp(itemC, knownC);
            byte[] t2FullThree = ItemSaveCodec.EncodeSaveBlock(
                8, 4,
                new List<SaveItemSlot>
                {
                    new SaveItemSlot(0, 0, 0, itemA),
                    new SaveItemSlot(1, 0, 0, itemBConfirmed),
                    new SaveItemSlot(2, 0, 0, itemC)
                });
            byte[] t2FewerEntries = BuildPayloadWithMissingSecondEntryAndCount(t2FullThree, 2);
            ItemIdentityTable.Reset();
            SaveDecodeResult t2FewerDecoded = ItemSaveCodec.DecodeSaveBlock(t2FewerEntries, threeWayIndex);

            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(itemA, knownA);
            ItemIdentityTable.Stamp(itemBConfirmed, knownB);
            byte[] t2TwoSlots = ItemSaveCodec.EncodeSaveBlock(
                8, 4,
                new List<SaveItemSlot>
                {
                    new SaveItemSlot(0, 0, 0, itemA),
                    new SaveItemSlot(1, 0, 0, itemBConfirmed)
                });
            byte[] t2ExtraEntryPayload = AppendExtraTrailerEntry(t2TwoSlots, 3, recordC);
            ItemIdentityTable.Reset();
            SaveDecodeResult t2ExtraDecoded = ItemSaveCodec.DecodeSaveBlock(t2ExtraEntryPayload, threeWayIndex);

            byte[] t2DuplicateSlotZeroPayload = AppendDuplicateSlotZeroEntry(t2TwoSlots, 3, recordC);
            ItemIdentityTable.Reset();
            SaveDecodeResult t2DupSlotZeroDecoded = ItemSaveCodec.DecodeSaveBlock(t2DuplicateSlotZeroPayload, threeWayIndex);

            byte[] t2HugeCountPayload = SetTrailerEntryCount(t2TwoSlots, ushort.MaxValue);
            ItemIdentityTable.Reset();
            SaveDecodeResult t2HugeDecoded = ItemSaveCodec.DecodeSaveBlock(t2HugeCountPayload, threeWayIndex);

            Check(report, t2FewerDecoded.Slots.Count == 3
                    && MatchesExpectedIdentity(t2FewerDecoded.Slots[0].Identity, recordA, true)
                    && !t2FewerDecoded.Slots[1].Identity.Stamped
                    && MatchesExpectedIdentity(t2FewerDecoded.Slots[2].Identity, recordC, true)
                    && t2ExtraDecoded.Slots.Count == 2
                    && MatchesExpectedIdentity(t2ExtraDecoded.Slots[0].Identity, recordA, true)
                    && MatchesExpectedIdentity(t2ExtraDecoded.Slots[1].Identity, recordB, true)
                    && t2ExtraDecoded.UnassignedTrailerBytes.Length > 0
                    && t2DupSlotZeroDecoded.Slots.Count == 2
                    && MatchesExpectedIdentity(t2DupSlotZeroDecoded.Slots[0].Identity, recordA, true)
                    && t2DupSlotZeroDecoded.UnassignedTrailerBytes.Length > 0
                    && t2HugeDecoded.Slots.Count == 2
                    && MatchesExpectedIdentity(t2HugeDecoded.Slots[0].Identity, recordA, true)
                    && MatchesExpectedIdentity(t2HugeDecoded.Slots[1].Identity, recordB, true),
                "p4-T2: entry count mismatches preserve valid slot bindings and keep unassignable trailer bytes");

            // T3: Corrupted entry and unsupported trailer bytes survive re-save verbatim (never collapsed to 0x0000).
            byte[] damagedMiddlePayload = CorruptSecondTrailerEntryFlags(t2FullThree);
            byte[] expectedDamagedBodyB = ExtractTrailerEntryBody(damagedMiddlePayload, 1);
            ItemIdentityTable.Reset();
            SaveDecodeResult t3DamagedDecode = ItemSaveCodec.DecodeSaveBlock(damagedMiddlePayload, threeWayIndex);
            byte[] t3Resaved = ItemSaveCodec.EncodeSaveBlock(
                8, 4,
                new List<SaveItemSlot>
                {
                    new SaveItemSlot(0, 0, 0, t3DamagedDecode.Slots[0].Item),
                    new SaveItemSlot(1, 0, 0, t3DamagedDecode.Slots[1].Item),
                    new SaveItemSlot(2, 0, 0, t3DamagedDecode.Slots[2].Item)
                });
            byte[] resavedBodyB = ExtractTrailerEntryBody(t3Resaved, 1);
            ItemIdentityTable.Reset();
            SaveDecodeResult t3Redecoded = ItemSaveCodec.DecodeSaveBlock(t3Resaved, threeWayIndex);

            byte[] t3UnsupportedTrailer = SetTrailerVersion(t2TwoSlots, 99);
            ItemIdentityTable.Reset();
            SaveDecodeResult t3UnsupportedDecode = ItemSaveCodec.DecodeSaveBlock(t3UnsupportedTrailer, threeWayIndex);
            byte[] t3UnsupportedResaved = ItemSaveCodec.EncodeFromDecodeResult(t3UnsupportedDecode);

            Check(report, BytesEqual(t3DamagedDecode.RawPayload, damagedMiddlePayload)
                    && expectedDamagedBodyB.Length > 0
                    && BytesEqual(t3DamagedDecode.Slots[1].Identity.RawEntryBytes, expectedDamagedBodyB)
                    && BytesEqual(resavedBodyB, expectedDamagedBodyB)
                    && t3Redecoded.Slots.Count == 3
                    && MatchesExpectedIdentity(t3Redecoded.Slots[0].Identity, recordA, true)
                    && !t3Redecoded.Slots[1].Identity.Stamped
                    && BytesEqual(t3Redecoded.Slots[1].Identity.RawEntryBytes, expectedDamagedBodyB)
                    && MatchesExpectedIdentity(t3Redecoded.Slots[2].Identity, recordC, true)
                    && t3UnsupportedDecode.TrailerStatus == "unsupported-version"
                    && t3UnsupportedDecode.UnassignedTrailerBytes.Length > 0
                    && BytesEqual(t3UnsupportedResaved, t3UnsupportedTrailer),
                "p4-T3: damaged entry bytes and unsupported trailers are preserved verbatim across re-save");

            // T4: Null/empty index safety + IdentityIndex.FindByGuid null-record resilience.
            IdentityIndex emptyIndex = IdentityIndex.Build(new IdentityRecord[0]);
            ItemIdentityTable.Reset();
            SaveDecodeResult t4NullIndex = ItemSaveCodec.DecodeSaveBlock(payloadA, null);
            ItemIdentityTable.Reset();
            SaveDecodeResult t4EmptyIndex = ItemSaveCodec.DecodeSaveBlock(payloadA, emptyIndex);
            byte[] t4Resaved = ItemSaveCodec.EncodeSingleItem(t4EmptyIndex.Slots[0].Item);
            ItemIdentityTable.Reset();
            SaveDecodeResult t4Recovered = ItemSaveCodec.DecodeSaveBlock(t4Resaved, threeWayIndex);

            IdentityIndex nullSafeIndex = IdentityIndex.Build(new List<IdentityRecord> { recordA });
            InjectNullRecordIntoIndex(nullSafeIndex, new AssetIdKey(EAssetType.ITEM, conflictItemId));
            List<IdentityRecord> nullSafeByGuid = nullSafeIndex.FindByGuid(recordA.Guid, 8);
            List<IdentityRecord> nullSafeFiltered = nullSafeIndex.FindByGuid(recordA.Guid, recordA.SourceKey, EAssetType.ITEM, 2);

            Check(report, t4NullIndex.Slots.Count == 1 && !t4NullIndex.Slots[0].Identity.Stamped
                    && t4NullIndex.Slots[0].Identity.WasHistoricallyConfirmed
                    && BytesEqual(t4NullIndex.Slots[0].Item.state, stateA)
                    && t4EmptyIndex.Slots.Count == 1 && !t4EmptyIndex.Slots[0].Identity.Stamped
                    && t4EmptyIndex.Slots[0].Identity.SourceKey == recordA.SourceKey
                    && t4Recovered.Slots.Count == 1
                    && MatchesExpectedIdentity(t4Recovered.Slots[0].Identity, recordA, true)
                    && nullSafeByGuid.Count == 1 && nullSafeFiltered.Count == 1
                    && !nullSafeIndex.IsCrossSourceConflict(new AssetIdKey(EAssetType.ITEM, conflictItemId)),
                "p4-T4: null/empty index preserves raw item and identity for later recovery and FindByGuid tolerates null entries");

            // T5: Per-slot resolution fault isolation (slot 1 throws; slots 0, 1, and 2 all survive).
            ItemIdentityTable.Reset();
            SaveDecodeResult t5FaultResult = ItemSaveCodec.DecodeSaveBlock(
                t2FullThree,
                threeWayIndex,
                null,
                delegate(IdentityIndex idx, EAssetType type, ushort id, ResolveContext ctx)
                {
                    if (ctx != null && string.Equals(ctx.CallerSourceKey, recordB.SourceKey, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("simulated slot 1 index lookup failure");
                    }
                    return ContextResolver.Resolve(idx, type, id, ctx);
                });

            Check(report, t5FaultResult.Slots.Count == 3
                    && MatchesExpectedIdentity(t5FaultResult.Slots[0].Identity, recordA, true)
                    && !t5FaultResult.Slots[1].Identity.Stamped
                    && t5FaultResult.Slots[1].Identity.SourceKey == recordB.SourceKey
                    && t5FaultResult.Slots[1].Identity.WasHistoricallyConfirmed
                    && BytesEqual(t5FaultResult.Slots[1].Item.state, stateB)
                    && MatchesExpectedIdentity(t5FaultResult.Slots[2].Identity, recordC, true)
                    && t5FaultResult.Warnings.Count > 0,
                "p4-T5: per-slot resolution exception isolates the failing slot without dropping subsequent items");

            // T6: Same-source GUID collision is never hidden behind unrelated sources sharing the same GUID.
            Guid sharedGuid = new Guid("eeeeeeee-5555-4000-8000-000000009999");
            List<IdentityRecord> t6Records = new List<IdentityRecord>();
            for (int otherIndex = 0; otherIndex < 10; otherIndex++)
            {
                t6Records.Add(Make((ushort)(8000 + otherIndex), sharedGuid, "workshop:8888", "Items/Other/item_" + otherIndex + ".dat", "Other " + otherIndex));
            }
            IdentityRecord dupGuidSrcA1 = Make(7101, sharedGuid, "workshop:1111", "Items/TargetA/guid_dup_1.dat", "DupGuid One");
            IdentityRecord dupGuidSrcA2 = Make(7102, sharedGuid, "workshop:1111", "Items/TargetA/guid_dup_2.dat", "DupGuid Two");
            t6Records.Add(dupGuidSrcA1);
            t6Records.Add(dupGuidSrcA2);
            IdentityIndex t6Index = IdentityIndex.Build(t6Records);

            Item t6Item = new Item(7103, 1, 100, new byte[] { 0x55 });
            ItemIdentityTable.Reset();
            ItemIdentity t6Known = new ItemIdentity();
            t6Known.Stamped = true;
            t6Known.WasHistoricallyConfirmed = true;
            t6Known.Key = new AssetIdKey(EAssetType.ITEM, 7103);
            t6Known.SourceKey = "workshop:1111";
            t6Known.RelativePath = "Items/TargetA/moved_missing_path.dat";
            t6Known.Guid = sharedGuid;
            t6Known.Name = "Moved Missing";
            ItemIdentityTable.Stamp(t6Item, t6Known);
            byte[] t6Payload = ItemSaveCodec.EncodeSingleItem(t6Item);

            ItemIdentityTable.Reset();
            SaveDecodeResult t6Decoded = ItemSaveCodec.DecodeSaveBlock(t6Payload, t6Index);
            Check(report, t6Index.FindByGuid(sharedGuid, "workshop:1111", EAssetType.ITEM, 2).Count == 2
                    && t6Decoded.Slots.Count == 1
                    && !t6Decoded.Slots[0].Identity.Stamped
                    && t6Decoded.Slots[0].Identity.SourceKey == "workshop:1111"
                    && t6Decoded.Slots[0].Identity.Guid == sharedGuid,
                "p4-T6: same-source GUID ambiguity stays unresolved even after 10 other-source GUID matches");

            // T7: WasConfirmed flag persists across missing-mod read + re-save, while unconfirmed stays 0.
            Item t7Item = new Item(conflictItemId, 1, 100, stateC);
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(t7Item, knownC);
            byte[] t7SaveOne = ItemSaveCodec.EncodeSingleItem(t7Item);
            byte[] t7BodyOne = ExtractTrailerEntryBody(t7SaveOne, 0);

            IdentityIndex onlyA = IdentityIndex.Build(new List<IdentityRecord> { recordA });
            ItemIdentityTable.Reset();
            SaveDecodeResult t7MissingDecode = ItemSaveCodec.DecodeSaveBlock(t7SaveOne, onlyA);
            byte[] t7SaveTwo = ItemSaveCodec.EncodeSingleItem(t7MissingDecode.Slots[0].Item);
            byte[] t7BodyTwo = ExtractTrailerEntryBody(t7SaveTwo, 0);

            Item t7NeverConfirmed = new Item(conflictItemId, 1, 100, stateC);
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(t7NeverConfirmed, ItemIdentity.PreservedUnresolved(
                EAssetType.ITEM, conflictItemId, recordC.SourceKey, recordC.RelativePath, recordC.Guid, recordC.Name, false, "unconfirmed", "never confirmed"));
            byte[] t7UnconfirmedSave = ItemSaveCodec.EncodeSingleItem(t7NeverConfirmed);
            byte[] t7UnconfirmedBody = ExtractTrailerEntryBody(t7UnconfirmedSave, 0);

            Check(report, t7BodyOne.Length > 0 && (t7BodyOne[0] & 0x02) != 0
                    && t7MissingDecode.Slots.Count == 1
                    && !t7MissingDecode.Slots[0].Identity.Stamped
                    && t7MissingDecode.Slots[0].Identity.WasHistoricallyConfirmed
                    && t7MissingDecode.Slots[0].HistoricallyConfirmed
                    && t7BodyTwo.Length > 0 && (t7BodyTwo[0] & 0x02) != 0
                    && t7UnconfirmedBody.Length > 0 && (t7UnconfirmedBody[0] & 0x02) == 0,
                "p4-T7: WasConfirmed flag stays 1 across missing-mod read/re-save while never-confirmed stays 0");
        }

        private static int FindTrailerMagicOffset(byte[] payload)
        {
            for (int index = payload.Length - 4; index >= 0; index--)
            {
                if (payload[index] == (byte)'U' && payload[index + 1] == (byte)'B'
                    && payload[index + 2] == (byte)'I' && payload[index + 3] == (byte)'D')
                {
                    return index;
                }
            }
            return -1;
        }

        private static byte[] ExtractTrailerEntryBody(byte[] payload, int targetEntryIndex)
        {
            int magic = FindTrailerMagicOffset(payload);
            if (magic < 0)
            {
                return new byte[0];
            }

            int cursor = magic + 8;
            for (int index = 0; index <= targetEntryIndex; index++)
            {
                if (cursor + 2 > payload.Length)
                {
                    return new byte[0];
                }

                int len = payload[cursor] | (payload[cursor + 1] << 8);
                cursor += 2;
                if (cursor + len > payload.Length)
                {
                    return new byte[0];
                }

                if (index == targetEntryIndex)
                {
                    byte[] body = new byte[len];
                    Buffer.BlockCopy(payload, cursor, body, 0, len);
                    return body;
                }
                cursor += len;
            }

            return new byte[0];
        }

        private static byte[] InflateFirstEntryLengthByTwo(byte[] payload)
        {
            byte[] copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            int magic = FindTrailerMagicOffset(copy);
            if (magic >= 0 && magic + 10 <= copy.Length)
            {
                int lenOffset = magic + 8;
                ushort oldLen = (ushort)(copy[lenOffset] | (copy[lenOffset + 1] << 8));
                ushort newLen = (ushort)(oldLen + 2);
                copy[lenOffset] = (byte)(newLen & 0xFF);
                copy[lenOffset + 1] = (byte)((newLen >> 8) & 0xFF);
            }
            return copy;
        }

        private static byte[] BuildPayloadWithMissingSecondEntryAndCount(byte[] threeEntryPayload, ushort newEntryCount)
        {
            int magic = FindTrailerMagicOffset(threeEntryPayload);
            int entry0LenOffset = magic + 8;
            int entry0Len = threeEntryPayload[entry0LenOffset] | (threeEntryPayload[entry0LenOffset + 1] << 8);
            int entry1Start = entry0LenOffset + 2 + entry0Len;
            int entry1Len = threeEntryPayload[entry1Start] | (threeEntryPayload[entry1Start + 1] << 8);
            int entry2Start = entry1Start + 2 + entry1Len;
            int tailLen = threeEntryPayload.Length - entry2Start;

            byte[] output = new byte[entry1Start + tailLen];
            Buffer.BlockCopy(threeEntryPayload, 0, output, 0, entry1Start);
            Buffer.BlockCopy(threeEntryPayload, entry2Start, output, entry1Start, tailLen);
            output[magic + 6] = (byte)(newEntryCount & 0xFF);
            output[magic + 7] = (byte)((newEntryCount >> 8) & 0xFF);
            return output;
        }

        private static byte[] AppendExtraTrailerEntry(byte[] twoSlotPayload, ushort newEntryCount, IdentityRecord record)
        {
            Item dummy = new Item(record.Id, 1, 100, new byte[0]);
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(dummy, ItemIdentity.FromRecord(record, true, "known-synthetic", "slot2"));
            byte[] three = ItemSaveCodec.EncodeSaveBlock(8, 4, new List<SaveItemSlot>
            {
                new SaveItemSlot(0, 0, 0, dummy),
                new SaveItemSlot(1, 0, 0, dummy),
                new SaveItemSlot(2, 0, 0, dummy)
            });
            byte[] slot2Body = ExtractTrailerEntryBody(three, 2);
            return AppendTrailerBodyWithCount(twoSlotPayload, newEntryCount, slot2Body);
        }

        private static byte[] AppendDuplicateSlotZeroEntry(byte[] twoSlotPayload, ushort newEntryCount, IdentityRecord record)
        {
            Item dummy = new Item(record.Id, 1, 100, new byte[0]);
            ItemIdentityTable.Reset();
            ItemIdentityTable.Stamp(dummy, ItemIdentity.FromRecord(record, true, "known-synthetic", "dup slot0"));
            byte[] single = ItemSaveCodec.EncodeSingleItem(dummy);
            byte[] slot0Body = ExtractTrailerEntryBody(single, 0);
            return AppendTrailerBodyWithCount(twoSlotPayload, newEntryCount, slot0Body);
        }

        private static byte[] AppendTrailerBodyWithCount(byte[] payload, ushort newEntryCount, byte[] body)
        {
            byte[] output = new byte[payload.Length + 2 + body.Length];
            Buffer.BlockCopy(payload, 0, output, 0, payload.Length);
            int magic = FindTrailerMagicOffset(output);
            output[magic + 6] = (byte)(newEntryCount & 0xFF);
            output[magic + 7] = (byte)((newEntryCount >> 8) & 0xFF);
            output[payload.Length] = (byte)(body.Length & 0xFF);
            output[payload.Length + 1] = (byte)((body.Length >> 8) & 0xFF);
            Buffer.BlockCopy(body, 0, output, payload.Length + 2, body.Length);
            return output;
        }

        private static byte[] SetTrailerEntryCount(byte[] payload, ushort entryCount)
        {
            byte[] copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            int magic = FindTrailerMagicOffset(copy);
            if (magic >= 0 && magic + 8 <= copy.Length)
            {
                copy[magic + 6] = (byte)(entryCount & 0xFF);
                copy[magic + 7] = (byte)((entryCount >> 8) & 0xFF);
            }
            return copy;
        }

        private static byte[] SetTrailerVersion(byte[] payload, byte version)
        {
            byte[] copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            int magic = FindTrailerMagicOffset(copy);
            if (magic >= 0 && magic + 5 <= copy.Length)
            {
                copy[magic + 4] = version;
            }
            return copy;
        }

        private static void InjectNullRecordIntoIndex(IdentityIndex index, AssetIdKey key)
        {
            FieldInfo byIdField = typeof(IdentityIndex).GetField("byId", BindingFlags.Instance | BindingFlags.NonPublic);
            Dictionary<AssetIdKey, List<IdentityRecord>> map = (Dictionary<AssetIdKey, List<IdentityRecord>>)byIdField.GetValue(index);
            map[key].Add(null);
        }

        private static bool MatchesExpectedIdentity(ItemIdentity actual, IdentityRecord expected, bool expectedInConflict)
        {
            if (actual == null || expected == null || !actual.Stamped)
            {
                return false;
            }

            return actual.Key.Type == expected.Type
                && actual.Key.Id == expected.Id
                && string.Equals(actual.SourceKey, expected.SourceKey, StringComparison.Ordinal)
                && string.Equals(actual.RelativePath, expected.RelativePath, StringComparison.Ordinal)
                && actual.Guid == expected.Guid
                && string.Equals(actual.Name, expected.Name, StringComparison.Ordinal)
                && actual.InConflictGroup == expectedInConflict;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            for (int index = 0; index < a.Length; index++)
            {
                if (a[index] != b[index])
                {
                    return false;
                }
            }

            return true;
        }

        private static byte[] CorruptSecondTrailerEntryFlags(byte[] payload)
        {
            byte[] copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);

            int magicIndex = FindTrailerMagicOffset(copy);
            if (magicIndex >= 0)
            {
                int entry0LenOffset = magicIndex + 8;
                int entry0Len = copy[entry0LenOffset] | (copy[entry0LenOffset + 1] << 8);
                int entry1FlagsOffset = entry0LenOffset + 2 + entry0Len + 2;
                if (entry1FlagsOffset < copy.Length)
                {
                    copy[entry1FlagsOffset] = 0xFF;
                }
            }

            return copy;
        }

        private static IdentityRecord Make(ushort id, Guid guid, string sourceKey, string relativePath, string name)
        {
            return new IdentityRecord
            {
                Type = EAssetType.ITEM,
                Id = id,
                Guid = guid,
                Name = name,
                AssetClassName = "ItemAsset",
                SourceKey = sourceKey,
                OriginName = sourceKey,
                RelativePath = relativePath,
                SourceMethod = sourceKey.StartsWith("workshop:", StringComparison.Ordinal) ? SourceKeyMethod.WorkshopFileId : SourceKeyMethod.OriginNameLiteral
            };
        }

        private static string Signature(IdentityIndex index)
        {
            StringBuilder text = new StringBuilder();
            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
            {
                text.Append(entry.Key.Type).Append(':').Append(entry.Key.Id).Append('=');
                for (int index2 = 0; index2 < entry.Value.Count; index2++)
                {
                    text.Append(entry.Value[index2].IdentityText).Append(';');
                }

                text.Append('\n');
            }

            return text.ToString();
        }

        private static void Check(SelfTestReport report, bool condition, string description)
        {
            report.Checks++;
            if (condition)
            {
                report.Lines.Add("  PASS  " + description);
                return;
            }

            report.Failures++;
            report.Lines.Add("  FAIL  " + description);
        }

        private static GroupAttribution AttributionFor(AttributionReport attribution, ushort id)
        {
            if (attribution == null)
            {
                return null;
            }

            for (int index = 0; index < attribution.Groups.Count; index++)
            {
                GroupAttribution group = attribution.Groups[index];
                if (group != null && group.Key.Id == id)
                {
                    return group;
                }
            }

            return null;
        }

        private static bool AllReasonsContain(AttributionReport attribution, string fragment)
        {
            if (attribution == null || attribution.Groups.Count == 0)
            {
                return false;
            }

            for (int index = 0; index < attribution.Groups.Count; index++)
            {
                GroupAttribution group = attribution.Groups[index];
                if (group == null || group.Reason == null || group.Reason.IndexOf(fragment, StringComparison.Ordinal) < 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static ResolveContext ResolveContextFor(string callerSourceKey, IDependencyProvider dependencies)
        {
            ResolveContext context = new ResolveContext();
            context.CallerSourceKey = callerSourceKey;
            context.CallerIsMap = false;
            context.Dependencies = dependencies;
            return context;
        }

        private static Guid ResolveGuid(int seed)
        {
            return new Guid(seed, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
        }

        /// <summary>
        /// Deterministic in-memory dependency graph for the offline self test; never touches Steam.
        /// </summary>
        private sealed class FakeDependencyProvider : IDependencyProvider
        {
            private static readonly string[] NoKeys = new string[0];

            private readonly string callerSourceKey;
            private readonly string[] dependencySourceKeys;

            public bool Throws;

            public FakeDependencyProvider(string callerSourceKey, string[] dependencySourceKeys)
            {
                this.callerSourceKey = callerSourceKey;
                this.dependencySourceKeys = dependencySourceKeys;
            }

            public IReadOnlyCollection<string> GetDependencySourceKeys(string sourceKey)
            {
                if (Throws)
                {
                    throw new InvalidOperationException("fake dependency failure");
                }

                if (string.Equals(sourceKey, callerSourceKey, StringComparison.Ordinal))
                {
                    return dependencySourceKeys ?? NoKeys;
                }

                return NoKeys;
            }
        }

        /// <summary>
        /// Deterministic stand-in for the runtime probe: it returns recorded facts instead of calling
        /// Assets.find, so attribution can be verified without Unity or the game files. It can also be
        /// told to throw for one id, which is how the isolation behaviour is covered.
        /// </summary>
        private sealed class FakeLiveProbe
        {
            private readonly Dictionary<ushort, LiveAssetFacts> facts = new Dictionary<ushort, LiveAssetFacts>();

            public ushort ThrowForId;
            public bool Throws;

            public void Set(ushort id, bool found, Guid guid, string name, string sourceKey, string relativePath)
            {
                LiveAssetFacts value = new LiveAssetFacts();
                value.Found = found;
                value.Guid = guid;
                value.Name = name;
                value.SourceKey = sourceKey;
                value.RelativePath = relativePath;
                facts[id] = value;
            }

            public LiveAssetFacts Probe(EAssetType type, ushort id)
            {
                if (Throws && id == ThrowForId)
                {
                    throw new InvalidOperationException("fake live probe failure");
                }

                LiveAssetFacts value;
                if (facts.TryGetValue(id, out value))
                {
                    return value;
                }

                return new LiveAssetFacts();
            }
        }

        /// <summary>
        /// Deterministic stand-in for the live identity source: it hands back a synthetic identity for
        /// every id, so stamping behaviour can be verified offline without calling Assets.find.
        /// </summary>
        private sealed class FakeItemIdentitySource : IItemIdentitySource
        {
            public string SourceKey = "workshop:2617687827";
            public string RelativePath = "Bundles/Items/fake.dat";

            // null keeps the historical behaviour (every id looks conflicting). Set it to make
            // the conflict flag observable both ways, which the P3-a assertions need.
            public ushort[] ConflictIds;

            public bool TryResolve(ushort id, out ItemIdentity identity)
            {
                ItemIdentity resolved = new ItemIdentity();
                resolved.Stamped = true;
                resolved.Key = new AssetIdKey(EAssetType.ITEM, id);
                resolved.SourceKey = SourceKey;
                resolved.RelativePath = RelativePath;
                resolved.Guid = ResolveGuid(7000 + id);
                resolved.Name = "fake item " + id;
                resolved.InConflictGroup = ConflictIds == null || Array.IndexOf(ConflictIds, id) >= 0;
                resolved.Method = "fake source";
                identity = resolved;
                return true;
            }
        }
    }
}
