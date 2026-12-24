using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using SDG.Unturned;
using Steamworks;
using UnboundID.Diagnostics;

namespace UnboundID.Resolution
{
    /// <summary>
    /// Steamworks UGC backend for WorkshopDependencyProvider. Reads a workshop item's soft
    /// dependencies (the "Required items" shown on the workshop page) through a details query with
    /// SetReturnChildren(true), then m_unNumChildren + GetQueryUGCChildren. This is the same first-party
    /// mechanism Unturned's DedicatedUGC uses to discover dependent items; the wrapper in this build
    /// exposes no GetItemDependencies method.
    ///
    /// Client/singleplayer uses SteamUGC; dedicated server uses SteamGameServerUGC. All calls are
    /// guarded: Steamworks.NET throws InvalidOperationException before Steam is initialized, and
    /// U3M/offline runs set Dedicator.offlineOnly. Any failure returns false with an error string and
    /// the provider stays fail-closed. Never blocks, never awaits on the main thread: completion arrives
    /// via Steamworks CallResult from the game's callback pump (SteamAPI.RunCallbacks /
    /// GameServer.RunCallbacks).
    /// </summary>
    internal static class SteamUgcDependencySource
    {
        private const int MaxChildren = 256;

        private sealed class PendingQuery
        {
            internal ulong CallKey;
            internal UGCQueryHandle_t Handle;
            internal ulong PublishedFileId;
            internal bool Dedicated;
            internal Action<WorkshopDependencyQueryOutcome> Completed;
            internal CallResult<SteamUGCQueryCompleted_t> CallResult;
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<ulong, PendingQuery> Pending = new Dictionary<ulong, PendingQuery>();
        private static readonly object FlagConversionSync = new object();
        private static readonly Dictionary<Type, MethodInfo> FlagConverters = new Dictionary<Type, MethodInfo>();

        internal static bool TryStartQuery(
            ulong publishedFileId,
            Action<WorkshopDependencyQueryOutcome> completed,
            out string error)
        {
            error = null;
            if (publishedFileId == 0UL)
            {
                error = "published file id is zero";
                return false;
            }
            if (completed == null)
            {
                error = "completion callback is null";
                return false;
            }

            // U3DS ships Dedicator.IsDedicatedServer as a const field with no getter while the client
            // assembly exposes a static property getter. Reading it directly emits a MemberRef that fails
            // at JIT on the other SKU (HostRoleProbe.cs:10-14), so use the cached reflection probe.
            bool dedicated = ReadIsDedicatedServer();
            UGCQueryHandle_t handle = UGCQueryHandle_t.Invalid;
            try
            {
                bool offline = ReadOfflineOnly();

                if (offline)
                {
                    error = "OfflineOnly mode: Steam UGC query is not available";
                    return false;
                }

                PublishedFileId_t[] ids = new PublishedFileId_t[] { new PublishedFileId_t(publishedFileId) };
                SteamAPICall_t call;

                if (dedicated)
                {
                    handle = SteamGameServerUGC.CreateQueryUGCDetailsRequest(ids, 1u);
                    if (handle == UGCQueryHandle_t.Invalid)
                    {
                        error = "CreateQueryUGCDetailsRequest returned an invalid handle (game server)";
                        return false;
                    }
                    if (!SteamGameServerUGC.SetReturnChildren(handle, true))
                    {
                        error = "SetReturnChildren failed (game server)";
                        return false;
                    }
                    call = SteamGameServerUGC.SendQueryUGCRequest(handle);
                    if (call == SteamAPICall_t.Invalid)
                    {
                        error = "SendQueryUGCRequest returned an invalid call (game server)";
                        return false;
                    }
                }
                else
                {
                    handle = SteamUGC.CreateQueryUGCDetailsRequest(ids, 1u);
                    if (handle == UGCQueryHandle_t.Invalid)
                    {
                        error = "CreateQueryUGCDetailsRequest returned an invalid handle";
                        return false;
                    }
                    if (!SteamUGC.SetReturnChildren(handle, true))
                    {
                        error = "SetReturnChildren failed";
                        return false;
                    }
                    call = SteamUGC.SendQueryUGCRequest(handle);
                    if (call == SteamAPICall_t.Invalid)
                    {
                        error = "SendQueryUGCRequest returned an invalid call";
                        return false;
                    }
                }

                Register(call, handle, publishedFileId, dedicated, completed);
                handle = UGCQueryHandle_t.Invalid;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.GetType().Name + ": " + exception.Message;
                return false;
            }
            finally
            {
                if (handle != UGCQueryHandle_t.Invalid)
                {
                    try
                    {
                        if (dedicated)
                        {
                            SteamGameServerUGC.ReleaseQueryUGCRequest(handle);
                        }
                        else
                        {
                            SteamUGC.ReleaseQueryUGCRequest(handle);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        /// <summary>
        /// Reads the host role through HostRoleProbe by reflection so the existing production-IL contract
        /// (d13de-g7/g11: no UnboundID production type other than HostRoleProbe/ReportFormatter carries a
        /// MemberRef to HostRoleProbe or Dedicator) keeps passing while preserving HostRoleProbe's
        /// cross-SKU/cached answer.
        /// </summary>
        private static bool ReadIsDedicatedServer()
        {
            try
            {
                Type probe = typeof(SteamUgcDependencySource).Assembly.GetType(
                    "UnboundID.Diagnostics.HostRoleProbe", false);
                MethodInfo method = probe == null ? null : probe.GetMethod(
                    "IsDedicatedServer", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                object result = method == null ? null : method.Invoke(null, null);
                return result is bool && (bool)result;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Converts a reflection-read command-line flag to bool. A bool value is taken directly;
        /// otherwise the runtime type's bool conversion (op_Implicit / op_Explicit / op_True, static,
        /// Public|NonPublic, cached MethodInfo) or a public bool Value property/field is used. This is
        /// required because Dedicator.offlineOnly is CommandLineFlag (implicit operator bool), whose
        /// boxed value is never a bool. null, missing, wrong-type or throwing shapes return false with
        /// result=false; no exception escapes.
        /// </summary>
        internal static bool TryConvertFlagToBool(object value, out bool result)
        {
            result = false;
            if (value == null)
            {
                return false;
            }

            if (value is bool)
            {
                result = (bool)value;
                return true;
            }

            try
            {
                Type type = value.GetType();
                MethodInfo converter = GetFlagConverter(type);
                if (converter != null)
                {
                    object converted = converter.Invoke(null, new object[] { value });
                    if (converted is bool)
                    {
                        result = (bool)converted;
                        return true;
                    }

                    return false;
                }

                const BindingFlags publicInstance = BindingFlags.Instance | BindingFlags.Public;
                PropertyInfo valueProperty = type.GetProperty("Value", publicInstance);
                if (valueProperty != null
                    && valueProperty.PropertyType == typeof(bool)
                    && valueProperty.GetIndexParameters().Length == 0)
                {
                    object member = valueProperty.GetValue(value, null);
                    if (member is bool)
                    {
                        result = (bool)member;
                        return true;
                    }

                    return false;
                }

                FieldInfo valueField = type.GetField("Value", publicInstance);
                if (valueField != null && valueField.FieldType == typeof(bool))
                {
                    object member = valueField.GetValue(value);
                    if (member is bool)
                    {
                        result = (bool)member;
                        return true;
                    }

                    return false;
                }
            }
            catch (Exception)
            {
            }

            result = false;
            return false;
        }

        private static MethodInfo GetFlagConverter(Type type)
        {
            lock (FlagConversionSync)
            {
                MethodInfo cached;
                if (FlagConverters.TryGetValue(type, out cached))
                {
                    return cached;
                }
            }

            MethodInfo found = FindFlagConverter(type);
            lock (FlagConversionSync)
            {
                FlagConverters[type] = found;
            }

            return found;
        }

        private static MethodInfo FindFlagConverter(Type type)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                string[] names = new string[] { "op_Implicit", "op_Explicit", "op_True" };
                MethodInfo[] methods = type.GetMethods(flags);
                for (int n = 0; n < names.Length; n++)
                {
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo method = methods[i];
                        if (method == null
                            || !string.Equals(method.Name, names[n], StringComparison.Ordinal)
                            || method.ReturnType != typeof(bool))
                        {
                            continue;
                        }

                        ParameterInfo[] parameters = method.GetParameters();
                        if (parameters.Length == 1 && parameters[0].ParameterType == type)
                        {
                            return method;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        /// <summary>
        /// Reads Dedicator.offlineOnly reflectively for the same contract reason as ReadIsDedicatedServer.
        /// Null/missing/throwing shapes mean "not offline" exactly as the direct read did. Both the field
        /// and property paths go through TryConvertFlagToBool so CommandLineFlag (implicit operator bool)
        /// is honoured instead of the always-false "value is bool" test.
        /// </summary>
        private static bool ReadOfflineOnly()
        {
            try
            {
                Type dedicator = typeof(Asset).Assembly.GetType("SDG.Unturned.Dedicator", false);
                if (dedicator == null)
                {
                    return false;
                }

                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo field = dedicator.GetField("offlineOnly", flags);
                if (field != null)
                {
                    object value = field.GetValue(null);
                    bool offline;
                    return TryConvertFlagToBool(value, out offline) && offline;
                }

                PropertyInfo property = dedicator.GetProperty("offlineOnly", flags);
                if (property != null)
                {
                    object value = property.GetValue(null, null);
                    bool offline;
                    return TryConvertFlagToBool(value, out offline) && offline;
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        private static void Register(
            SteamAPICall_t call,
            UGCQueryHandle_t handle,
            ulong publishedFileId,
            bool dedicated,
            Action<WorkshopDependencyQueryOutcome> completed)
        {
            PendingQuery query = new PendingQuery();
            query.CallKey = call.m_SteamAPICall;
            query.Handle = handle;
            query.PublishedFileId = publishedFileId;
            query.Dedicated = dedicated;
            query.Completed = completed;
            query.CallResult = CallResult<SteamUGCQueryCompleted_t>.Create(
                delegate(SteamUGCQueryCompleted_t callback, bool ioFailure)
                {
                    OnQueryCompleted(query, callback, ioFailure);
                });

            lock (Sync)
            {
                Pending[query.CallKey] = query;
            }
            query.CallResult.Set(call);
        }

        private static void OnQueryCompleted(
            PendingQuery query,
            SteamUGCQueryCompleted_t callback,
            bool ioFailure)
        {
            lock (Sync)
            {
                PendingQuery stored;
                if (Pending.TryGetValue(query.CallKey, out stored) && ReferenceEquals(stored, query))
                {
                    Pending.Remove(query.CallKey);
                }
            }

            WorkshopDependencyQueryOutcome outcome = new WorkshopDependencyQueryOutcome();
            try
            {
                if (callback.m_handle != query.Handle)
                {
                    outcome.Error = "UGC callback handle mismatch";
                }
                else if (ioFailure)
                {
                    outcome.Error = "Steam UGC query IO failure";
                }
                else if (callback.m_eResult != EResult.k_EResultOK)
                {
                    outcome.Error = "Steam UGC query result " + callback.m_eResult;
                }
                else if (callback.m_unNumResultsReturned < 1u)
                {
                    outcome.Error = "Steam UGC query returned no results";
                }
                else
                {
                    SteamUGCDetails_t details;
                    bool gotDetails = query.Dedicated
                        ? SteamGameServerUGC.GetQueryUGCResult(query.Handle, 0u, out details)
                        : SteamUGC.GetQueryUGCResult(query.Handle, 0u, out details);
                    if (!gotDetails)
                    {
                        outcome.Error = "GetQueryUGCResult failed";
                    }
                    else if (details.m_nPublishedFileId.m_PublishedFileId != query.PublishedFileId)
                    {
                        outcome.Error = "published file id mismatch";
                    }
                    else if (details.m_eResult != EResult.k_EResultOK)
                    {
                        outcome.Error = "item query result " + details.m_eResult;
                    }
                    else if (details.m_eFileType == EWorkshopFileType.k_EWorkshopFileTypeCollection)
                    {
                        // A collection's children are its members, not the Required items of the parent.
                        // Treat it as confirmed-empty dependencies instead of reading members as deps.
                        outcome.Completed = true;
                        outcome.ChildIds = new ulong[0];
                    }
                    else
                    {
                        uint childCount = details.m_unNumChildren;
                        if (childCount == 0u)
                        {
                            outcome.Completed = true;
                            outcome.ChildIds = new ulong[0];
                        }
                        else if (childCount > (uint)MaxChildren)
                        {
                            // Never silently truncate a dependency list. Log once here and fail-closed with
                            // an empty set; the provider keeps fail-closed (and may retry on a later load).
                            UnboundIDPlugin.SafeLogWarning("workshop dependency children exceeded limit for "
                                + query.PublishedFileId + ": count=" + childCount + " max=" + MaxChildren
                                + "; dependency signal stays fail-closed");
                            outcome.Completed = false;
                            outcome.ChildIds = new ulong[0];
                            outcome.Error = "children count " + childCount + " exceeds MaxChildren " + MaxChildren;
                        }
                        else
                        {
                            int take = (int)childCount;
                            PublishedFileId_t[] children = new PublishedFileId_t[take];
                            bool gotChildren = query.Dedicated
                                ? SteamGameServerUGC.GetQueryUGCChildren(query.Handle, 0u, children, (uint)take)
                                : SteamUGC.GetQueryUGCChildren(query.Handle, 0u, children, (uint)take);
                            if (!gotChildren)
                            {
                                outcome.Error = "GetQueryUGCChildren failed";
                            }
                            else
                            {
                                ulong[] ids = new ulong[children.Length];
                                for (int i = 0; i < children.Length; i++)
                                {
                                    ids[i] = children[i].m_PublishedFileId;
                                }
                                outcome.Completed = true;
                                outcome.ChildIds = ids;
                            }
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                outcome.Completed = false;
                outcome.ChildIds = null;
                outcome.Error = exception.GetType().Name + ": " + exception.Message;
            }
            finally
            {
                try
                {
                    if (query.Dedicated)
                    {
                        SteamGameServerUGC.ReleaseQueryUGCRequest(query.Handle);
                    }
                    else
                    {
                        SteamUGC.ReleaseQueryUGCRequest(query.Handle);
                    }
                }
                catch (Exception)
                {
                }

                // Safe, idempotent disposal: clear the field first so no path can dispose twice, then
                // dispose the CallResult (Steamworks.NET also guards m_bDisposed internally).
                try
                {
                    CallResult<SteamUGCQueryCompleted_t> callResult = query.CallResult;
                    if (callResult != null)
                    {
                        query.CallResult = null;
                        callResult.Dispose();
                    }
                }
                catch (Exception)
                {
                }
            }

            try
            {
                StringBuilder childLog = new StringBuilder();
                if (outcome.ChildIds != null)
                {
                    for (int i = 0; i < outcome.ChildIds.Length; i++)
                    {
                        if (childLog.Length > 0) childLog.Append(',');
                        childLog.Append(outcome.ChildIds[i]);
                    }
                }
                UnboundIDPlugin.SafeLog("workshop UGC query " + query.PublishedFileId + ": result="
                    + callback.m_eResult + ", resultsReturned=" + callback.m_unNumResultsReturned
                    + ", ioFailure=" + ioFailure + ", completed=" + outcome.Completed
                    + ", children=[" + childLog + "], error=" + (outcome.Error ?? string.Empty));
            }
            catch (Exception)
            {
            }

            try
            {
                query.Completed(outcome);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("workshop dependency completion handler failed: "
                    + exception.Message);
            }
        }
    }
}
