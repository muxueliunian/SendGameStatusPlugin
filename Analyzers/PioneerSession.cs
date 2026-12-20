using Gallop;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SendGameStatusPlugin;

internal sealed record PioneerEvent(int turn, int event_id, int story_id, int? choice);
internal sealed record PioneerRace(int turn, int program_id, int result_rank, int? fans_gained);
internal sealed record PioneerTrain(int turn, int command_id, int[] training_partner_array, int[] evaluation);

internal sealed class PioneerSpecialty
{
    public int[] shared = new int[6];
    public int @event;
}

/// <summary>每次输出均携带的已发生事实。所有 turn 与台服原包相同，从 1 起。</summary>
internal sealed class PioneerHistory
{
    public bool complete;
    public string? incomplete_reason;
    public int[] train_click_counts = new int[5];
    public int skill_pt_spent;
    public int? tickets;
    public List<PioneerRace> race_history = [];
    public List<PioneerEvent> events_seen = [];
    public PioneerSpecialty active = new();
    public PioneerSpecialty next = new();
    public List<PioneerTrain> trains = [];
}

/// <summary>只消费已到达的请求与响应。中途接入或丢失历史时明确标记，不补造行动。</summary>
internal sealed class PioneerSession(int charaId)
{
    public int CharaId { get; } = charaId;
    public PioneerHistory History { get; private set; } = new();

    int day;
    int actions;
    int actionDay;
    int skillPt;
    int fans;
    (int Turn, int Program, int Fans)? race;
    SingleModeEventInfo[] pending = [];
    SingleModeCommandInfo[] commands = [];
    int[] bonds = [];

    void Missing(string reason)
    {
        History.complete = false;
        History.incomplete_reason ??= $"T{day:D2} {reason}";
    }

    public void Observe(string endpoint, PioneerRequest? request, PioneerResponse response, string? stage, int[]? disabled)
    {
        var chara = response.Chara!;
        int turn = chara.turn;
        var action = endpoint is "exec_command" or "shima_training_exec" or "race_entry";
        if (day == 0)
        {
            day = turn;
            skillPt = chara.skill_point;
            var savedStage = endpoint == "load" ? stage : action && request is not null ? "train" : null;
            if (endpoint == "start" && turn == 1)
                History.complete = true;
            else if (savedStage is null || !Restore(chara, savedStage, request))
                Missing($"首次收到 {endpoint}，无法匹配完整存档，请在同一回合重新读档");
        }
        if (turn < day || turn > day + 1)
            Missing($"{endpoint} 回合不连续，响应为 T{turn:D2}");
        if (request is not null && request.Turn != day)
            Missing($"{endpoint} 请求回合为 T{request.Turn:D2}，与当前回合不符");
        if (endpoint is not ("check_event" or "change_short_cut") && response.Events is { } events
            && pending.Any(e => events.All(next => next.event_id != e.event_id)))
            Missing($"{endpoint} 前有未确认的事件消失");

        History.skill_pt_spent += Math.Max(0, skillPt - chara.skill_point);
        if (action)
        {
            if (actions + 1 != day)
                Missing($"{endpoint} 行动不连续，上一行动为 T{actions:D2}");
            if (actionDay != day)
                Missing($"{endpoint} 缺少当日行动前的主页");
            actions = day;
            History.active = new();
            if (endpoint == "race_entry")
                race = (day, request?.Program ?? 0, fans);
            else
                ObserveCommand(response.Result, request);
        }
        if (endpoint == "check_event")
            ObserveEvent(request);
        if (response.RaceHistory is { } races)
            ObserveRaces(races, chara.fans);

        // 结果有时已进入次日。必须先记本次行动产生的增益，再按回合滚动。
        foreach (var partner in response.Effects ?? [])
        {
            foreach (var effect in partner.effect_array ?? [])
            {
                if (effect.effect_type != 19)
                    continue;
                if (endpoint == "check_event")
                    History.next.@event = effect.effect_value;
                else if (partner.training_partner_id is >= 1 and <= 6)
                    History.next.shared[partner.training_partner_id - 1] = effect.effect_value;
            }
        }
        if (turn != day)
        {
            History.active = IsCamp(turn) ? new() : History.next;
            History.next = new();
        }
        if (turn >= 73 || turn <= 3)
            History.tickets = 0;
        else if (!IsCamp(turn))
            History.tickets = response.Island?.shima_training_info?.remain_num;
        else if (response.Island?.shima_training_gain_info?.gain_num > 0 || endpoint == "shima_training_exec")
            History.tickets = null;

        day = turn;
        skillPt = chara.skill_point;
        fans = chara.fans;
        // 部分非事件端点不携带待选列表，不能据此清空已知事件。
        if (response.Events is { } updated)
            pending = updated;
        if (stage is null)
            return;

        var expected = stage == "plan" && turn != 3 ? turn : turn - 1;
        if (actions != expected)
            Missing($"决策前应有 {expected} 次行动，实际记录到第 {actions} 回合");
        if (race is { } entry)
            Missing($"缺少 T{entry.Turn:D2} 的赛果");
        actionDay = stage == "train" ? turn : 0;
        commands = Available(response.Home, disabled);
        bonds = Bonds(chara.evaluation_info_array);
    }

    static SingleModeCommandInfo[] Available(SingleModeHomeInfo? home, int[]? disabled)
        => (home?.command_info_array ?? []).Where(c => c.is_enable == 1
            && disabled?.Contains(c.command_id) != true
            && home?.disable_command_info_array?.Any(d => d.command_id == c.command_id) != true).ToArray();

    static int[] Bonds(EvaluationInfo[] evaluations)
        => evaluations.Where(e => e.target_id is >= 1 and <= 6)
            .OrderBy(e => e.target_id).Select(e => e.evaluation).ToArray();

    static bool IsCamp(int turn) => turn is >= 37 and <= 40 or >= 61 and <= 64 or >= 73;

    void ObserveCommand(SingleModeCommandResult? result, PioneerRequest? request)
    {
        if (result is not { command_id: > 0 })
        {
            Missing("缺少行动结果");
            return;
        }
        int id = result.command_id;
        // 外出请求选择主页上的指令组。具体外出由服务端抽取，结果编号不是组号。
        if (request is { CommandType: 3, Command: 0, CommandGroup: > 0 })
        {
            if (!commands.Any(c => c.command_type == 3 && c.command_id == request.CommandGroup))
                Missing($"行动前主页没有可用的外出组 {request.CommandGroup}");
            else if (id == 3101 || GameGlobal.ToTrainIndex.ContainsKey(id))
                Missing($"外出组 {request.CommandGroup} 收到训练结果 {id}");
            return;
        }
        if (request is null)
        {
            // 休息、保健室的具体结果和行动前指令已足够，不涉及训练次数与站位。
            if (!commands.Any(c => c.command_id == id && c.command_type is 7 or 8))
                Missing($"行动结果 {id} 缺少配对请求");
            return;
        }
        if (request.Command != id)
        {
            Missing($"请求指令 {request.Command} 与行动结果 {id} 不符");
            return;
        }
        if (result.result_state != 2 || !GameGlobal.ToTrainIndex.TryGetValue(id, out var slot))
            return;
        if (GameGlobal.TrainIds[slot] == id)
            History.train_click_counts[slot]++;

        var command = commands.FirstOrDefault(c => c.command_id == id);
        if (command?.training_partner_array is not { } partners || bonds.Length != 6)
        {
            Missing($"训练 {id} 缺少行动前站位或六张卡的牵绊");
            return;
        }
        // 友情固有要看行动前的牵绊。卡型、解锁条件与累计上限由剧本侧判定。
        History.trains.Add(new(day, id, partners, bonds));
    }

    void ObserveEvent(PioneerRequest? request)
    {
        // 已知的唯一非塔克事件不依赖选项历史。实际数值和次日增益均来自响应。
        if (request is null && pending is [{ story_id: > 0 } only] && only.story_id / 1000 != 809049)
            return;
        if (request is null || pending.FirstOrDefault(e => e.event_id == request.Event) is not { } e)
        {
            Missing(request is null ? "事件结算缺少配对请求" : $"事件 {request.Event} 缺少对应的待选剧情");
            return;
        }
        if (e.story_id / 1000 == 809049)
            History.events_seen.Add(new(day, e.event_id, e.story_id, request.Choice == 0 ? null : request.Choice));
    }

    void ObserveRaces(SingleRaceHistory[] races, int currentFans)
    {
        // 以最新赛果为准，读档及续关时不重复累加粉丝。
        var previous = History.race_history;
        History.race_history = [];
        foreach (var r in races)
        {
            var before = previous.FirstOrDefault(p => p.turn == r.turn && p.program_id == r.program_id);
            var gain = race is { } entry && entry.Turn == r.turn && entry.Program == r.program_id
                ? currentFans - entry.Fans : before?.fans_gained;
            History.race_history.Add(new(r.turn, r.program_id, r.result_rank, gain));
        }
        // 报名请求只用于补算单场粉丝数。赛果列表本身可独立确认已经完成的比赛。
        if (race is { } current && races.Any(r => r.turn == current.Turn))
            race = null;
    }

    // load 的角色数据是决策前状态。直接行动的响应可能已跨日，必须用请求定位行动前的快照。
    bool Restore(SingleModeChara chara, string stage, PioneerRequest? request)
    {
        var path = Path.Combine(GameStatusOutput.PluginDataDirectory, "thisTurn.json");
        if (!File.Exists(path))
            return false;
        try
        {
            var frame = JObject.Parse(File.ReadAllText(path));
            var island = frame["pioneer"];
            var saved = island?["chara_info"];
            var turn = request?.Turn ?? chara.turn;
            var basic = frame["baseGame"];
            if (basic?.Value<int>("single_mode_chara_id") != CharaId
                || basic.Value<int>("scenarioId") != (int)ScenarioType.Pioneer || basic.Value<int?>("turn") != turn - 1
                || island?.Value<int>("version") != 1 || island.Value<string>("stage") != stage
                || saved?.Value<int>("turn") != turn || saved.Value<int>("card_id") != chara.card_id
                || saved.Value<int>("scenario_id") != chara.scenario_id
                || saved.Value<int>("playing_state") != (stage == "train" ? 1 : 35)
                || saved.Value<int?>("skill_point") is not int points || saved.Value<int?>("fans") is not int savedFans
                || !JToken.DeepEquals(saved["support_card_array"], GameStatusSend_Pioneer.Deck(chara))
                || island["history"]?.ToObject<PioneerHistory>() is not
                    { complete: true, train_click_counts.Length: 5, active.shared.Length: 6, next.shared.Length: 6,
                        trains: not null, events_seen: not null, race_history: not null } history)
                return false;
            if (request is null)
            {
                if (points != chara.skill_point || savedFans != chara.fans)
                    return false;
            }
            else
            {
                if (chara.turn < turn || chara.turn > turn + 1
                    || request.Vital is int vital && saved.Value<int?>("vital") != vital
                    || island["home_info"]?.ToObject<SingleModeHomeInfo>() is not { } home
                    || island["home_info"]?["disable_command_id_array"]?.ToObject<int[]>() is not { } disabled
                    || saved["evaluation_info_array"]?.ToObject<EvaluationInfo[]>() is not { } evaluations)
                    return false;
                var available = Available(home, disabled);
                var command = request.Command == 0 ? request.CommandGroup : request.Command;
                if (!available.Any(c => c.command_id == command && c.command_type == request.CommandType)
                    || !Enumerable.Range(1, 6).All(slot => evaluations.Count(e => e.target_id == slot) == 1))
                    return false;
                if (command == 3101 && (history.tickets is not > 0 || home.special_home_id is 1 or 2 or 7 or 8
                    || !available.Any(c => GameGlobal.TrainIds.Contains(c.command_id))))
                    return false;
                if (command == 401 && island["race_condition_array"]?.Any(r => r.Value<int>("program_id") == request.Program) != true)
                    return false;
                commands = available;
                bonds = Bonds(evaluations);
                actionDay = turn;
            }
            day = turn;
            actions = stage == "plan" && turn != 3 ? turn : turn - 1;
            skillPt = points;
            fans = savedFans;
            History = history;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or FormatException or InvalidCastException or OverflowException or InvalidOperationException)
        {
            return false;
        }
    }
}
