using System.Runtime.CompilerServices;
using Gallop;
using UmamusumeResponseAnalyzer.Plugin;

namespace SendGameStatusPlugin;

/// <summary>只展开 start / load 的 common 层，保留各端点实际提供的数据。</summary>
internal sealed record PioneerResponse(
    SingleModeChara? Chara,
    SingleModeHomeInfo? Home,
    SingleModeEventInfo[]? Events,
    SingleModeRaceCondition[]? Races,
    SingleModePioneerDataSet? Island,
    GainPartnerSupportEffect[]? Effects = null,
    SingleModeCommandResult? Result = null,
    SingleRaceHistory[]? RaceHistory = null,
    bool InRace = false)
{
    public static PioneerResponse? Start(SingleModePioneerStartResponse response)
        => response.data?.single_mode_start_common is { } c
            ? new(c.chara_info, c.home_info, c.unchecked_event_array, c.race_condition_array, response.data.pioneer_data_set)
            : null;

    public static PioneerResponse? Load(SingleModePioneerLoadResponse response)
        => response.data?.single_mode_load_common is { } c
            ? new(c.chara_info, c.home_info, c.unchecked_event_array, c.race_condition_array, response.data.pioneer_data_set,
                RaceHistory: c.race_history, InRace: c.race_start_info is not null)
            : null;

    public static PioneerResponse? Command(SingleModePioneerExecCommandResponse response)
        => response.data is { } d
            ? new(d.chara_info, d.home_info, d.unchecked_event_array, d.race_condition_array, d.pioneer_data_set,
                d.gain_partner_support_effect_array, d.command_result)
            : null;

    public static PioneerResponse? Event(SingleModePioneerCheckEventResponse response)
        => response.data is { } d
            ? new(d.chara_info, d.home_info, d.unchecked_event_array, d.race_condition_array, d.pioneer_data_set,
                d.gain_partner_support_effect_array, InRace: d.race_start_info is not null)
            : null;

    public static PioneerResponse? RaceEnd(SingleModePioneerRaceEndResponse response)
        => response.data is { } d
            ? new(d.chara_info, d.home_info, null, d.race_condition_array, d.pioneer_data_set, RaceHistory: d.race_history)
            : null;

    // 赛后、待处理事件和比赛中间帧只更新历史。T3 规划带当日站位，后续规划发生在行动之后。
    public string? Stage()
    {
        if (Chara is not { state: not (2 or 3), turn: >= 1 and <= 78, support_card_array.Length: 6 }
            || Events is not { Length: 0 } || InRace || Island?.pioneer_info is null)
            return null;

        if (Chara.playing_state == 35 && Chara.turn is 12 or 24 or 36 or 48)
            return "plan";
        if (Home?.command_info_array is not { Length: > 0 } commands)
            return null;
        var slots = commands.Where(c => GameGlobal.ToTrainIndex.ContainsKey(c.command_id))
            .Select(c => GameGlobal.ToTrainIndex[c.command_id]).Distinct().Count();
        return Chara.playing_state switch
        {
            35 when Chara.turn == 3 && slots == 5 => "plan",
            1 when slots == 5 => "train",
            1 when slots == 0 && commands.Any(c => c.command_id == 401 && c.is_enable == 1) => "train",
            _ => null
        };
    }
}

internal sealed record PioneerRequest(int Turn, int Event = 0, int Choice = 0, int Program = 0,
    int Command = 0, int CommandType = 0, int CommandGroup = 0, int? Vital = null);

public partial class SendGameStatusPlugin
{
    const string PioneerPath = "/umamusume/single_mode_pioneer/";
    const string PioneerCommands = "exec_command|shima_training_exec";
    const string PioneerEvents = "check_event|continue|change_short_cut|finish_claw_crane|check_point|planning|pioneer_live|pioneer_complete|race_entry|race_out|gain_skills";

    readonly object pioneerGate = new();
    readonly Dictionary<Guid, PioneerRequest> pioneerRequests = [];
    readonly Dictionary<Guid, PioneerHomeFields> pioneerHomes = [];
    readonly HashSet<Guid> pioneerResponses = [];
    PioneerSession? pioneerSession;

    void RegisterPioneer(IPluginContext context)
    {
        var analyzers = context.Analyzers;
        EndpointPattern Match(string endpoints) => EndpointPattern.Regex($"^{PioneerPath}(?:{endpoints})$");
        void Request<T>(string endpoint, Func<T, PioneerRequest?> read)
            => analyzers.Register<T>(AnalyzerKind.Request, [EndpointPattern.Exact(PioneerPath + endpoint)], invocation =>
            {
                if (read(invocation.Payload) is { } request)
                {
                    if (endpoint == "shima_training_exec")
                        ActionLog.Record(endpoint, request.Turn, [], invocation.Headers.RequestId);
                    lock (pioneerGate)
                        pioneerRequests[invocation.Headers.RequestId] = request;
                }
                return ValueTask.CompletedTask;
            }, priority: 2);

        Request<SingleModePioneerCheckEventRequest>("check_event", r =>
            r.single_mode_check_event_request_common is { } c ? new(c.current_turn, c.event_id, c.choice_number) : null);
        Request<SingleModePioneerExecCommandRequest>("exec_command", r =>
            r.single_mode_exec_command_request_common is { } c
                ? new(c.current_turn, Command: c.command_id, CommandType: c.command_type,
                    CommandGroup: c.command_group_id, Vital: c.current_vital) : null);
        Request<SingleModePioneerShimaTrainingExecRequest>("shima_training_exec", r =>
            new(r.current_turn, Command: 3101, CommandType: 1));
        Request<SingleModePioneerRaceEntryRequest>("race_entry", r =>
            r.single_mode_race_entry_request_common is { } c
                ? new(c.current_turn, Program: c.program_id, Command: 401, CommandType: 4) : null);

        analyzers.Register<SingleModePioneerPlanningRequest>(AnalyzerKind.Request,
            [EndpointPattern.Exact(PioneerPath + "planning")], invocation =>
            {
                var request = invocation.Payload;
                var plan = (request.planning_info_array ?? []).OrderBy(p => p.priority).ToArray();
                ActionLog.Record("planning", request.current_turn, new() { ["planning_info_array"] = plan },
                    invocation.Headers.RequestId);
                return ValueTask.CompletedTask;
            }, priority: 2);

        // 同一响应先取台服补充字段，再由宿主按 Gallop 投影。两路只用 RequestId 配对。
        analyzers.Register<ReadOnlyMemory<byte>>(AnalyzerKind.Response,
            [Match($"start|load|{PioneerCommands}|{PioneerEvents}")], invocation =>
            {
                if (PioneerHomeFields.Read(invocation.Payload) is { } home)
                    lock (pioneerGate)
                        pioneerHomes[invocation.Headers.RequestId] = home;
                return ValueTask.CompletedTask;
            }, priority: 1);

        void Response<T>(string endpoints, Func<T, PioneerResponse?> read)
            => analyzers.Register<T>(AnalyzerKind.Response, [Match(endpoints)], invocation =>
            {
                ObservePioneer(invocation.Headers.RequestId, invocation.Endpoint.Path[PioneerPath.Length..], read(invocation.Payload));
                return ValueTask.CompletedTask;
            }, priority: 2);

        Response<SingleModePioneerStartResponse>("start", PioneerResponse.Start);
        Response<SingleModePioneerLoadResponse>("load", PioneerResponse.Load);
        Response<SingleModePioneerExecCommandResponse>(PioneerCommands, PioneerResponse.Command);
        Response<SingleModePioneerCheckEventResponse>(PioneerEvents, PioneerResponse.Event);
        Response<SingleModePioneerRaceEndResponse>("race_end", PioneerResponse.RaceEnd);
    }

    void ObservePioneer(Guid id, string endpoint, PioneerResponse? response)
    {
        lock (pioneerGate)
        {
            pioneerRequests.Remove(id, out var request);
            pioneerHomes.Remove(id, out var home);
            if (response?.Chara is not { scenario_id: (int)ScenarioType.Pioneer, single_mode_chara_id: > 0 } chara)
                return;

            if (pioneerSession?.CharaId != chara.single_mode_chara_id)
            {
                pioneerSession = new PioneerSession(chara.single_mode_chara_id);
                pioneerResponses.Clear();
                pioneerRequests.Clear();
                pioneerHomes.Clear();
            }
            if (!pioneerResponses.Add(id))
                return;

            var stage = response.Stage();
            pioneerSession.Observe(endpoint, request, response, stage, home?.Disabled);
            if (stage is not null && pluginContext!.IsPluginAvailable("EventLoggerPlugin"))
                WritePioneer(response, home, pioneerSession.History, stage, endpoint);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WritePioneer(PioneerResponse response, PioneerHomeFields? home, PioneerHistory history,
        string stage, string endpoint)
    {
        var frame = new GameStatusSend_Pioneer(response, home, history, stage, endpoint);
        GameStatusOutput.WriteScenarioData(frame, frame.baseGame.turn);
    }
}
