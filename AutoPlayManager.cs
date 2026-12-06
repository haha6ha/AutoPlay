using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using HarmonyLib;
using Zenject;
using BeatLeader.Models;
using BeatLeader.Models.Replay;
using BeatLeader.Replayer;

namespace AutoPlay
{
    public class AutoPlayManager
    {
        private static AutoPlayManager _instance;
        public static AutoPlayManager Instance => _instance ??= new AutoPlayManager();

        private bool _isProcessing = false;

        public async void StartAutoPlay(StandardLevelDetailView view = null)
        {
            if (_isProcessing)
            {
                Plugin.Log?.Warn("AutoPlay is already generating a replay. Please wait...");
                return;
            }

            try
            {
                _isProcessing = true;

                BeatmapLevel beatmapLevel = null;
                BeatmapKey beatmapKey = default;

                // 1. First priority: from StandardLevelDetailView directly
                if (view == null)
                {
                    view = Resources.FindObjectsOfTypeAll<StandardLevelDetailView>().FirstOrDefault();
                }

                if (view != null)
                {
                    var levelField = typeof(StandardLevelDetailView).GetField("_beatmapLevel", BindingFlags.NonPublic | BindingFlags.Instance);
                    beatmapLevel = levelField?.GetValue(view) as BeatmapLevel;
                    beatmapKey = view.beatmapKey;
                }

                // 2. Second priority: from BeatLeader.LeaderboardState
                if (beatmapLevel == null)
                {
                    var stateType = AccessTools.TypeByName("BeatLeader.LeaderboardState");
                    if (stateType != null)
                    {
                        var levelProp = stateType.GetProperty("SelectedBeatmapLevel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        var keyProp = stateType.GetProperty("SelectedBeatmapKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        beatmapLevel = (BeatmapLevel)levelProp?.GetValue(null);
                        beatmapKey = (BeatmapKey)keyProp?.GetValue(null);
                    }
                }

                if (beatmapLevel == null)
                {
                    Plugin.Log?.Warn("No beatmap currently selected!");
                    return;
                }

                Plugin.Log?.Info($"Generating AutoPlay for: {beatmapLevel.songName} [{beatmapKey.difficulty}]");

                BeatmapLevelsModel levelsModel = null;
                try
                {
                    levelsModel = ProjectContext.Instance.Container.Resolve<BeatmapLevelsModel>();
                }
                catch { }

                if (levelsModel == null && ReplayerMenuLoader.Instance != null)
                {
                    var field = typeof(ReplayerMenuLoader).GetField("_levelsModel", BindingFlags.NonPublic | BindingFlags.Instance);
                    levelsModel = field?.GetValue(ReplayerMenuLoader.Instance) as BeatmapLevelsModel;
                }

                if (levelsModel == null)
                {
                    Plugin.Log?.Error("Could not find BeatmapLevelsModel!");
                    return;
                }

                var result = await levelsModel.LoadBeatmapLevelDataAsync(beatmapLevel.levelID, BeatmapLevelDataVersion.Original, CancellationToken.None);
                if (result.isError || result.beatmapLevelData == null)
                {
                    Plugin.Log?.Error("Failed to load beatmap level data!");
                    return;
                }

                PlayerDataModel playerDataModel = null;
                try { playerDataModel = ProjectContext.Instance.Container.Resolve<PlayerDataModel>(); } catch { }
                if (playerDataModel == null) playerDataModel = Resources.FindObjectsOfTypeAll<PlayerDataModel>().FirstOrDefault();
                GameplayModifiers modifiers = playerDataModel?.playerData?.gameplayModifiers ?? GameplayModifiers.noModifiers;

                // 玩家是不是左手模式: 是的话回放也按左手模式生成 (谱面镜像 + 回放标记为左手),
                // 回放器启动时会按回放里的 leftHanded 重新设置游戏, 所以这两处必须一致.
                bool leftHanded = playerDataModel?.playerData?.playerSpecificSettings?.leftHanded ?? false;
                Plugin.Log?.Info($"Player left-handed mode: {leftHanded}");

                var dataLoader = new BeatmapDataLoader();
                var beatmapData = await dataLoader.LoadBeatmapDataAsync(
                    result.beatmapLevelData,
                    beatmapKey,
                    beatmapLevel.beatsPerMinute,
                    false,
                    null,
                    null,
                    BeatmapLevelDataVersion.Original,
                    modifiers,
                    new PlayerSpecificSettings(),
                    false
                );

                if (beatmapData == null)
                {
                    Plugin.Log?.Error("Failed to parse beatmap data!");
                    return;
                }

                string hash = beatmapLevel.levelID.StartsWith("custom_level_")
                    ? beatmapLevel.levelID.Substring("custom_level_".Length)
                    : beatmapLevel.levelID;

                var replay = AutoPlayGenerator.GenerateReplay(beatmapData, beatmapLevel, beatmapKey, hash, modifiers, leftHanded);
                ReplayFileSaver.SaveReplay(replay, hash, beatmapKey.difficulty.ToString());

                var dummyPlayer = new Player
                {
                    id = "Auto Play",
                    name = "Auto Play"
                };

                Plugin.Log?.Info($"Starting BeatLeader Replayer with modifiers: {AutoPlayMath.EncodeModifiers(modifiers)}");
                var replayerSettings = ReplayerSettings.UserSettings ?? new ReplayerSettings();
                replayerSettings.IgnoreModifiers = false;
                await StartReplayCompat(ReplayerMenuLoader.Instance, replay, dummyPlayer, replayerSettings);
            }
            catch (Exception ex)
            {
                Plugin.Log?.Error($"Error during AutoPlay generation: {ex}");
            }
            finally
            {
                _isProcessing = false;
            }
        }

        // BeatLeader 0.10.x 把 StartReplayAsync 的签名换了 (player 类型变成 IPlayer,
        // 多插了一个 BattleRoyaleReplayData 参数, 返回值变成 Task<bool>), 旧版是
        // Task StartReplayAsync(Replay, Player, ReplayerSettings, Action).
        // 直接写死参数列表在新版上会找不到对应的重载, 运行时抛 MissingMethodException,
        // 回放文件存下来了但播放器起不来. 这里按参数类型匹配着调, 新旧签名都认得.
        private static async Task StartReplayCompat(object loader, Replay replay, Player player, ReplayerSettings settings)
        {
            var overloads = loader.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "StartReplayAsync")
                .OrderByDescending(m => m.GetParameters().Length);

            foreach (var method in overloads)
            {
                var parameters = method.GetParameters();
                var args = new object[parameters.Length];
                bool bindable = true;

                for (int i = 0; i < parameters.Length; i++)
                {
                    var pType = parameters[i].ParameterType;
                    if (pType.IsInstanceOfType(replay)) args[i] = replay;
                    else if (pType.IsInstanceOfType(player)) args[i] = player;
                    else if (pType.IsInstanceOfType(settings)) args[i] = settings;
                    else if (pType == typeof(CancellationToken)) args[i] = CancellationToken.None;
                    else if (!pType.IsValueType) args[i] = null; // Action 回调, BattleRoyaleReplayData? 等
                    else if (parameters[i].HasDefaultValue) args[i] = parameters[i].DefaultValue;
                    else { bindable = false; break; }
                }

                if (!bindable) continue;

                await (Task)method.Invoke(loader, args);
                return;
            }

            throw new MissingMethodException("ReplayerMenuLoader.StartReplayAsync: 没找到能对上的重载 (BeatLeader API 可能又变了).");
        }
    }
}


