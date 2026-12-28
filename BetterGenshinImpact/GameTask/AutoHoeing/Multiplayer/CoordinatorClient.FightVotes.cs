#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

public partial class CoordinatorClient
{
    // 只读本场已投票人数。旧服务端缺字段、未登记或断线时不能把未知当成零票。
    internal async Task<(int Count, bool Terminal)?> QueryFightVotesAsync(string syncKey, CancellationToken ct)
    {
        var session = _roomSession;
        if (_gateway == null || session == null || !IsConnected || !IsInRoom || IsReconnecting) return null;
        var generation = session.TransportGeneration;
        try
        {
            var response = await _gateway.QueryAsync(
                GatewayProtocol.Names.FightGetStatus, new { syncKey }, null, ct).ConfigureAwait(false);
            if (!IsCurrentTransport(session, generation) || ct.IsCancellationRequested) return null;
            if (response.GetBool("terminal")) return (0, true);
            int done = response.GetInt("doneCount", -1);
            int participants = response.GetInt("participantCount", -1);
            if (participants <= 0 || done < 0 || done > participants) return null;
            return (done, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[联机] 战斗票数不可用，保留常规检查 syncKey={Key}", syncKey);
            return null;
        }
    }
}
