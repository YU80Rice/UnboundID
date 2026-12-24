using System;
using System.Collections.Generic;
using System.Globalization;
using SDG.Unturned;
using Steamworks;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Commands
{
    /// <summary>
    /// /id read-only query command (blueprint E). It uses only the existing Commander/chat
    /// permission gates; this plugin installs no chat permission handler and never changes the
    /// original permission delegates. Output is private to the executor (player) or CommandWindow (console).
    /// </summary>
    internal sealed class IdCommand : Command
    {
        public IdCommand()
        {
            _command = "id";
            _info = "查看编号对应物品 / 本服来源编号表（只读）";
            _help = "id [编号]";
        }

        protected override void execute(CSteamID executorID, string parameter)
        {
            if (!Provider.isServer)
            {
                CommandWindow.LogError("Command only available on the server.");
                return;
            }

            try
            {
                Rc8ReadySnapshot snapshot = Rc8RuntimeSupport.AcquireReadySnapshot();
                if (snapshot == null || snapshot.Readiness == null || !snapshot.Readiness.Ready)
                {
                    Rc8RuntimeSupport.ReportReadyFailure(executorID);
                    return;
                }

                Rc8SourceNumberView numbers;
                Rc8AliasView aliases;
                bool storeHealthy;
                bool storeCorrupted;
                string sourceError;
                Rc8SourceRuntime.TryGetViews(snapshot.Index, out numbers, out aliases, out storeHealthy, out storeCorrupted, out sourceError);
                string argument = (parameter ?? string.Empty).Trim();
                string currentMapSourceKey = Rc8RuntimeSupport.GetCurrentMapSourceKey();
                bool rich = Rc8RuntimeSupport.IsPlayerExecutor(executorID);

                if (argument.Length == 0)
                {
                    Rc8IdTableData table = Rc8RuntimeSupport.BuildIdTableData(snapshot.Index, numbers, aliases, currentMapSourceKey);
                    Rc8RenderedMessage message = Rc8ChatRenderer.RenderIdTable(table, rich);
                    Rc8RuntimeSupport.SendRendered(message, executorID, rich);
                    return;
                }

                string normalized = Rc8Input.NormalizeFullWidth(argument);
                if (normalized.IndexOf('/') >= 0 || normalized.IndexOf('@') >= 0 || normalized.IndexOf(' ') >= 0 || normalized.IndexOf('\t') >= 0)
                {
                    Rc8RuntimeSupport.ReportError(executorID, "用法：/id 或 /id <物品编号>；本次未发放。", null);
                    return;
                }
                for (int index = 0; index < normalized.Length; index++)
                {
                    char ch = normalized[index];
                    if (ch < '0' || ch > '9')
                    {
                        Rc8RuntimeSupport.ReportError(executorID, "用法：/id 或 /id <物品编号>；本次未发放。", null);
                        return;
                    }
                }
                ushort id;
                if (!ushort.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out id))
                {
                    Rc8RuntimeSupport.ReportError(executorID, "用法：/id 或 /id <物品编号>；本次未发放。", null);
                    return;
                }

                List<IdentityRecord> records;
                Rc8RuntimeSupport.TryGetRecords(snapshot.Index, id, out records);
                Rc8CandidateSet set = Rc8RuntimeSupport.BuildCandidateSet(
                    records,
                    snapshot.Live,
                    numbers,
                    aliases,
                    true,
                    Rc8TargetMode.Self,
                    null,
                    false,
                    1u,
                    currentMapSourceKey);
                bool corrupted = (numbers == null || numbers.Corrupted) || storeCorrupted;
                bool healthy = numbers != null && numbers.Healthy && storeHealthy && !storeCorrupted;
                Rc8RenderedMessage query = Rc8ChatRenderer.RenderIdQuery(set, id, corrupted, healthy, rich);
                Rc8RuntimeSupport.SendRendered(query, executorID, rich);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("id command failed: " + exception.Message);
                Rc8RuntimeSupport.ReportError(executorID, "查询失败，请稍后重试；本次未发放。", null);
            }
        }
    }
}
