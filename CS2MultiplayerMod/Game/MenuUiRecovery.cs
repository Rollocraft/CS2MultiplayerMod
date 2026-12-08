using System;
using System.Collections.Generic;
using Colossal.IO.AssetDatabase;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using Game.SceneFlow;
using Game.UI.Menu;
using Unity.Entities;

namespace CS2MultiplayerMod.Game
{
    /// <summary>
    /// Restores the mod's interface when its UI module did not make it into the main menu. Either the mod
    /// loaded after the menu was drawn (usually the launch that installs an update; an idle menu never
    /// re-renders its button column), or another mod's module threw: the interface registers all modules in
    /// one pass, and the first one that throws takes every later one down with it. The module list is
    /// announced again, empty, then ours alone, then with the others behind it.
    /// </summary>
    internal sealed class MenuUiRecovery
    {
        /// <summary>Module id in <c>UI/mod.json</c>, which is what the .mjs is registered under.</summary>
        private const string UiModuleId = "CS2MultiplayerMod";

        /// <summary>Grace after the module reports in before the button counts as missing.</summary>
        private const float SettleSeconds = 5f;

        /// <summary>Grace on the main menu when the module never reported in.</summary>
        private const float MissingModuleSeconds = 10f;

        private const float RetrySeconds = 10f;

        /// <summary>
        /// Each list must land a frame after the one before, or the two collapse into an unchanged value.
        /// </summary>
        private const float StepSeconds = 0.5f;

        private const int MaxAttempts = 2;

        /// <summary>Frames to keep retrying a list before giving up on it.</summary>
        private const int MaxStepFrames = 300;

        private readonly List<string[]> _pendingLists = new List<string[]>(2);
        private float _nextListAt;
        private int _stepFrames;
        private int _attempts;
        private float _lastAttemptAt = float.NegativeInfinity;
        private float _menuSeenAt = float.NaN;

        public void Update(World world, bool moduleReady, float moduleReadyAt, bool buttonSeen)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;

            // An outstanding list would leave the mods without their interface for the session.
            if (_pendingLists.Count > 0)
            {
                _stepFrames++;
                if (now < _nextListAt && _stepFrames < MaxStepFrames) return;
                if (!Announce(_pendingLists[0]) && _stepFrames < MaxStepFrames) return;
                _pendingLists.RemoveAt(0);
                _nextListAt = now + StepSeconds;
                _stepFrames = 0;
                return;
            }

            if (buttonSeen || _attempts >= MaxAttempts) return;
            if (!MenuIsIdle(world)) return;
            if (float.IsNaN(_menuSeenAt)) _menuSeenAt = now;

            float since = moduleReady ? moduleReadyAt : _menuSeenAt;
            float grace = moduleReady ? SettleSeconds : MissingModuleSeconds;
            if (float.IsNaN(since) || now - since < grace) return;
            if (now - _lastAttemptAt < RetrySeconds) return;
            _lastAttemptAt = now;

            // No asset means the .mjs is genuinely absent; nothing to announce.
            if (!TryFindModules(out string own, out List<string> others, out string otherNames)) return;
            if (!Announce(new string[0])) return;

            _attempts++;
            _pendingLists.Add(new[] { own });
            if (others.Count > 0)
            {
                others.Insert(0, own);
                _pendingLists.Add(others.ToArray());
            }
            _nextListAt = now + StepSeconds;
            _stepFrames = 0;
            SyncLog.Warn(LogTopic.Ui,
                (moduleReady
                    ? "The main-menu Multiplayer button never reached the menu - the mod finished loading after the menu was drawn. "
                    : others.Count > 0
                        ? "The multiplayer UI module never registered; a module of another mod probably failed first (" +
                          otherNames + "). "
                        : "The multiplayer UI module never registered. ") +
                "Rebuilding the menu interface (attempt " + _attempts + " of " + MaxAttempts + ").");
        }

        /// <summary>Idle main menu, no session: the re-announce restarts every mod's UI registration.</summary>
        private static bool MenuIsIdle(World world)
        {
            GameManager manager = GameManager.instance;
            if (manager == null || manager.gameMode != global::Game.GameMode.MainMenu) return false;
            if (manager.isGameLoading) return false;
            if (Mod.Service != null && Mod.Service.Session.Role != SessionRole.None) return false;
            if (world == null) return false;

            MenuUISystem menu = world.GetExistingSystemManaged<MenuUISystem>();
            return menu != null && menu.activeScreen == MenuUISystem.MenuScreen.Menu;
        }

        /// <summary>
        /// The UI modules the game has registered; false when ours is not among them. A module is listed even
        /// when its mod's DLL did not load.
        /// </summary>
        internal static bool TryFindModules(out string own, out List<string> others, out string otherNames)
        {
            own = null;
            others = new List<string>();
            var names = new List<string>();
            try
            {
                foreach (UIModuleAsset asset in AssetDatabase.global.GetAssets(default(SearchFilter<UIModuleAsset>)))
                {
                    if (asset == null) continue;
                    if (asset.moduleInfo.m_ModuleId == UiModuleId)
                    {
                        own = asset.couiPath;
                        continue;
                    }
                    others.Add(asset.couiPath);
                    names.Add(asset.name);
                }
            }
            catch (Exception e)
            {
                SyncLog.Warn(LogTopic.Ui, "Could not look up the mod's UI module: " + e.Message);
            }

            otherNames = string.Join(", ", names);
            return own != null;
        }

        private static bool Announce(string[] locations)
        {
            GameManager manager = GameManager.instance;
            if (manager == null || manager.userInterface == null) return false;

            global::Game.UI.AppBindings bindings = manager.userInterface.appBindings;
            if (bindings == null) return false;

            try
            {
                // Keeps the order, which is the order the modules register in.
                bindings.UpdateActiveUIModsLocation(locations);
            }
            catch (Exception e)
            {
                SyncLog.Warn(LogTopic.Ui, "UI module re-announce failed: " + e.Message);
                return false;
            }

            return true;
        }
    }
}
