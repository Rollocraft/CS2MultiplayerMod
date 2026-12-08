using System;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Game.Diagnostics;
using Game.Tools;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Sync.Infrastructure
{
    /// <summary>
    /// Stops other mods from writing the local player's net tool options onto a remote batch. Their passes
    /// take every new Temp edge for the local preview.
    /// </summary>
    internal sealed class NetToolOptionHold
    {
        private static readonly string[] PassNames =
        {
            "Anarchy.Systems.NetworkAnarchy.TempNetworkSystem",
        };

        private readonly ComponentSystemBase[] _passes = new ComponentSystemBase[PassNames.Length];
        private readonly bool[] _held = new bool[PassNames.Length];
        private int _scannedSystems = -1;
        private bool _holding;
        private ToolBaseSystem _toolWhenHeld;

        /// <summary>Call once the local preview is out of the frame and before the batch generates.</summary>
        public void Hold(World world, ToolBaseSystem activeTool)
        {
            FindPasses(world);
            for (int i = 0; i < _passes.Length; i++)
            {
                if (_passes[i] == null || !_passes[i].Enabled) continue;
                _passes[i].Enabled = false;
                _held[i] = true;
                _holding = true;
                _toolWhenHeld = activeTool;
            }
        }

        /// <summary>
        /// Call in the same frame, after generation. The passes set their own state on a tool change, so a
        /// changed tool means that state already stands.
        /// </summary>
        public void Release(ToolBaseSystem activeTool)
        {
            if (!_holding) return;
            for (int i = 0; i < _passes.Length; i++)
            {
                if (_held[i] && activeTool == _toolWhenHeld) _passes[i].Enabled = true;
                _held[i] = false;
            }
            _holding = false;
            _toolWhenHeld = null;
        }

        // Mods can load after this one, so a changed system count means looking again.
        private void FindPasses(World world)
        {
            if (world.Systems.Count == _scannedSystems) return;
            _scannedSystems = world.Systems.Count;
            for (int i = 0; i < _scannedSystems; i++)
            {
                ComponentSystemBase system = world.Systems[i];
                int pass = Array.IndexOf(PassNames, system.GetType().FullName);
                if (pass < 0 || _passes[pass] == system) continue;
                _passes[pass] = system;
                SyncLog.Detail(LogTopic.Nets, "NetSync: holding " + PassNames[pass] +
                    " while other players' roads are built.");
            }
        }
    }
}
