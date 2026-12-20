using EventLoggerPlugin;
using Gallop;
using Newtonsoft.Json.Linq;

namespace SendGameStatusPlugin;

/// <summary>无人岛稳定行动和规划帧。通用段供旧工具识别剧本，剧本段保留台服展示值。</summary>
internal sealed class GameStatusSend_Pioneer : IHasBaseGame
{
    public GameStatusSend_Base<PersonBase> baseGame { get; }
    public object pioneer { get; }

    internal GameStatusSend_Pioneer(PioneerResponse data, PioneerHomeFields? extra, PioneerHistory history,
        string stage, string endpoint)
    {
        var chara = data.Chara!;
        // 评价后的规划不需要主页。保持空列表与消费端的固定结构一致。
        var home = data.Home?.command_info_array is not null ? data.Home : new SingleModeHomeInfo { command_info_array = [] };
        var island = data.Island!;
        baseGame = new(CheckEventContext.From(chara, home), EventLogger.Current)
        {
            scenarioId = (int)ScenarioType.Pioneer,
            source = endpoint == "load" || endpoint == "start" ? "load" : stage == "plan" ? "special" : "command",
            isAfterTraining = stage == "plan" && chara.turn != 3,
            isFullGame = history.complete,
            skillPtSpent = history.skill_pt_spent,
            raceHistory = history.race_history.Where(r => r.result_rank == 1).Select(r => r.turn - 1).ToArray(),
            isRacing = stage == "train" && home.command_info_array.Any(c => c.command_id == 401 && c.is_enable == 1)
                && !home.command_info_array.Any(c => GameGlobal.ToTrainIndex.ContainsKey(c.command_id) && c.is_enable == 1)
        };
        if (history.complete)
            baseGame.trainLevelCount = history.train_click_counts;

        foreach (var person in island.evaluation_info_array ?? [])
        {
            if (person.target_id is >= 1 and <= 6)
                baseGame.persons[person.target_id - 1].charaId = person.chara_id;
        }
        var tucker = chara.support_card_array.FirstOrDefault(c => c.support_card_id is 30257 or 10128);
        if (tucker is not null)
        {
            var friend = chara.evaluation_info_array.First(e => e.target_id == tucker.position);
            baseGame.persons[tucker.position - 1].personType = 1;
            baseGame.friend_stage = friend.is_outing == 1 ? 2 : history.events_seen.Any(e => e.story_id == 809049001) ? 1 : 0;
            baseGame.friend_outgoingUsed = friend.story_step;
        }

        pioneer = new
        {
            version = 1,
            stage,
            chara_info = Chara(chara),
            home_info = Home(home, extra),
            race_condition_array = (data.Races ?? []).Select(r => new { r.program_id }),
            pioneer_data_set = island,
            history
        };
    }

    // 只投影决策所需字段。不能序列化整个 chara 或支援卡，里面有好友和租卡人的标识。
    static object Chara(SingleModeChara c) => new
    {
        c.turn, c.playing_state, c.scenario_id, c.card_id, c.route_id, c.route_race_id_array,
        c.speed, c.stamina, c.power, c.guts, c.wiz,
        c.max_speed, c.max_stamina, c.max_power, c.max_guts, c.max_wiz,
        c.vital, c.max_vital, c.motivation, c.fans, c.skill_point,
        c.proper_ground_turf, c.proper_ground_dirt,
        c.proper_distance_short, c.proper_distance_mile, c.proper_distance_middle, c.proper_distance_long,
        c.proper_running_style_nige, c.proper_running_style_senko, c.proper_running_style_sashi, c.proper_running_style_oikomi,
        c.skill_array, c.skill_tips_array, c.chara_effect_id_array, c.training_level_info_array,
        support_card_array = Deck(c),
        evaluation_info_array = c.evaluation_info_array.Select(e => new
        {
            e.target_id, e.evaluation, e.is_outing, e.story_step, e.is_appear
        })
    };

    internal static JArray Deck(SingleModeChara chara)
        => JArray.FromObject(chara.support_card_array.OrderBy(s => s.position)
            .Select(s => new { s.position, s.support_card_id, s.limit_break_count, s.exp }));

    static object Home(SingleModeHomeInfo home, PioneerHomeFields? extra) => new
    {
        home.race_entry_restriction,
        home.special_home_id,
        disable_command_info_array = home.disable_command_info_array ?? [],
        disable_command_id_array = home.command_info_array.Length == 0 ? [] : extra?.Disabled,
        command_info_array = home.command_info_array.Select(c => new
        {
            c.command_type, c.command_id, c.is_enable, c.failure_rate,
            c.training_partner_array, c.tips_event_partner_array, c.params_inc_dec_info_array,
            level = extra != null && extra.Levels.TryGetValue(c.command_id, out var level) ? (int?)level : null
        })
    };
}
