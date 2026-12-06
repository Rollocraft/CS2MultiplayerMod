using System;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Game.Sync.Commands;

namespace CS2MultiplayerMod.NetworkTests
{
    /// <summary>
    /// Offline protocol, serialization, and hostile-payload checks covering all Park Adventures DLC
    /// and CS2 1.7.0f1 commands, snapshots, surface layers, custom fence colors, and flags.
    /// </summary>
    internal static class ParkAdventuresCodecChecks
    {
        private static readonly VisualColorSet SampleColor = new VisualColorSet
        {
            R0 = 0.1f, G0 = 0.2f, B0 = 0.3f, A0 = 1.0f,
            R1 = 0.4f, G1 = 0.5f, B1 = 0.6f, A1 = 0.75f,
            R2 = 0.8f, G2 = 0.9f, B2 = 0.0f, A2 = 0.5f,
        };

        public static void Run()
        {
            Check(ProtocolConstants.ProtocolVersion == 81, "ProtocolVersion must be 81.");
            CheckServiceAccountingSnapshot();
            CheckAreaCommands();
            CheckNetPlacementCommand();
            CheckNetReplaceCommand();
            CheckObjectToolOperationCommand();
            CheckServiceDistrictAssignmentCommand();
            CheckLeisureProgressionSnapshot();
            CheckLeisureDistrictSnapshot();
            Console.WriteLine("Park Adventures codec and hostile-payload checks passed.");
        }

        private static void CheckServiceAccountingSnapshot()
        {
            var s = new ServiceAccountingSnapshot();
            s.Services.Add(new ServiceAccountingService
            {
                PrefabName = "ParkServicePrefab",
                WorkplacesX = 12, WorkplacesY = 8, WorkplacesZ = 4, Count = 3,
                BaseCost = 1500, Wages = 900, FullWages = 1000,
                Fees = new[]
                {
                    new ServiceAccountingFee { PlayerResource = 13, Export = 10f, Internal = 420.5f, ExportCount = 1f, InternalCount = 85f },
                    new ServiceAccountingFee { PlayerResource = 0, Internal = 12f },
                },
                Upkeeps = new[] { new ServiceAccountingUpkeep { Resource = 1L << 40, FullCost = 500, Amount = 25, Cost = 450 } },
            });
            foreach (int src in ServiceAccountingSnapshot.FeeIncomeSources) s.SetIncome(src, (src + 1) * 100);
            s.SetIncome(14, 7777);
            foreach (int src in ServiceAccountingSnapshot.FeeAndUpkeepExpenseSources) s.SetExpense(src, (src + 1) * 50);
            s.SetExpense(15, 4321);

            byte[] encoded = WriteSnapshot(s.Write);
            ServiceAccountingSnapshot d = ServiceAccountingSnapshot.Read(new NetworkReader(encoded));
            Check(d.Services.Count == 1 && d.Services[0].PrefabName == "ParkServicePrefab" &&
                  d.Services[0].Fees.Length == 2 && d.Services[0].Fees[0].PlayerResource == 13 &&
                  d.Services[0].Fees[0].Internal == 420.5f && d.GetIncome(14) == 7777 && d.GetExpense(15) == 4321,
                "ServiceAccountingSnapshot round-trip failed.");

            foreach (byte[] badFees in new[] { new byte[] { 14 }, new byte[] { 13, 13 } })
            {
                var bad = new ServiceAccountingSnapshot();
                var fees = new ServiceAccountingFee[badFees.Length];
                for (int i = 0; i < badFees.Length; i++) fees[i] = new ServiceAccountingFee { PlayerResource = badFees[i] };
                bad.Services.Add(new ServiceAccountingService { PrefabName = "ParkServicePrefab", Fees = fees });
                Reject(() => bad.Write(new NetworkWriter()), "ServiceAccounting Write rejects invalid/duplicate fee");
                Reject(() => ServiceAccountingSnapshot.Read(new NetworkReader(
                        RawServiceAccounting(badFees, ServiceAccountingSnapshot.FeeIncomeSources.Length, ServiceAccountingSnapshot.FeeAndUpkeepExpenseSources.Length))),
                    "ServiceAccounting Read rejects invalid/duplicate fee");
            }
            Reject(() => ServiceAccountingSnapshot.Read(new NetworkReader(
                    RawServiceAccounting(new byte[0], ServiceAccountingSnapshot.FeeIncomeSources.Length - 1, ServiceAccountingSnapshot.FeeAndUpkeepExpenseSources.Length))),
                "ServiceAccounting Read rejects incomplete income");
            Reject(() => ServiceAccountingSnapshot.Read(new NetworkReader(
                    RawServiceAccounting(new byte[0], ServiceAccountingSnapshot.FeeIncomeSources.Length, ServiceAccountingSnapshot.FeeAndUpkeepExpenseSources.Length - 1))),
                "ServiceAccounting Read rejects incomplete expense");
            Reject(() => ServiceAccountingSnapshot.Read(new NetworkReader(AppendByte(encoded, 0x01))),
                "ServiceAccounting Read rejects trailing bytes");
        }

        private static byte[] RawServiceAccounting(byte[] fees, int incomeCount, int expenseCount)
        {
            var w = new NetworkWriter();
            w.WriteShort(1); w.WriteString("ParkServicePrefab");
            for (int i = 0; i < 8; i++) w.WriteInt(0);
            w.WriteShort((short)fees.Length);
            for (int i = 0; i < fees.Length; i++) { w.WriteByte(fees[i]); for (int f = 0; f < 6; f++) w.WriteFloat(0f); }
            w.WriteShort(0);
            w.WriteShort((short)incomeCount);
            for (int i = 0; i < incomeCount; i++) { w.WriteByte((byte)ServiceAccountingSnapshot.FeeIncomeSources[i]); w.WriteInt(100); }
            w.WriteShort((short)expenseCount);
            for (int i = 0; i < expenseCount; i++) { w.WriteByte((byte)ServiceAccountingSnapshot.FeeAndUpkeepExpenseSources[i]); w.WriteInt(50); }
            return w.ToArray();
        }

        private static void CheckAreaCommands()
        {
            var x = new[] { 10f, 20f, 20f }; var y = new[] { 0f, 0f, 0f }; var z = new[] { 10f, 10f, 20f }; var el = new[] { 0f, 1.5f, 0f };
            for (byte layer = 0; layer <= 2; layer++)
            {
                AreaCreateCommand c = AreaCreateCommand.Decode(new AreaCreateCommand { PrefabName = "P", SurfaceLayer = layer, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode());
                AreaUpdateCommand u = AreaUpdateCommand.Decode(new AreaUpdateCommand { PrefabName = "P", SurfaceLayer = layer, AnchorX = 15f, AnchorZ = 15f, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode());
                AreaDeleteCommand d = AreaDeleteCommand.Decode(new AreaDeleteCommand { PrefabName = "P", SurfaceLayer = layer, NodeX = 10f, NodeZ = 10f, NodeCount = 3 }.Encode());
                Check(c.CommandId == AreaCreateCommand.Id && c.SurfaceLayer == layer && c.NodeX.Length == 3 && c.NodeElevation[1] == 1.5f &&
                      u.CommandId == AreaUpdateCommand.Id && u.SurfaceLayer == layer && u.AnchorX == 15f &&
                      d.CommandId == AreaDeleteCommand.Id && d.SurfaceLayer == layer && d.NodeCount == 3,
                    "Area round-trip failed for layer " + layer);
            }
            CheckLayerWire("AreaCreate",
                new AreaCreateCommand { PrefabName = "P", SurfaceLayer = 0, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode(),
                new AreaCreateCommand { PrefabName = "P", SurfaceLayer = 1, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode(),
                b => AreaCreateCommand.Decode(b),
                () => new AreaCreateCommand { PrefabName = "P", SurfaceLayer = 3, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode());
            CheckLayerWire("AreaUpdate",
                new AreaUpdateCommand { PrefabName = "P", SurfaceLayer = 0, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode(),
                new AreaUpdateCommand { PrefabName = "P", SurfaceLayer = 1, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode(),
                b => AreaUpdateCommand.Decode(b),
                () => new AreaUpdateCommand { PrefabName = "P", SurfaceLayer = 3, NodeX = x, NodeY = y, NodeZ = z, NodeElevation = el }.Encode());
            CheckLayerWire("AreaDelete",
                new AreaDeleteCommand { PrefabName = "P", SurfaceLayer = 0, NodeCount = 3 }.Encode(),
                new AreaDeleteCommand { PrefabName = "P", SurfaceLayer = 1, NodeCount = 3 }.Encode(),
                b => AreaDeleteCommand.Decode(b),
                () => new AreaDeleteCommand { PrefabName = "P", SurfaceLayer = 3, NodeCount = 3 }.Encode());
        }

        private static void CheckNetPlacementCommand()
        {
            foreach (bool native in new[] { false, true })
            {
                uint flags = native ? 0x100000u : 0u;
                foreach (bool hasColor in new[] { false, true })
                {
                    NetPlacementCommand copy = NetPlacementCommand.Decode(SampleNetPlacement(native, flags, hasColor, SampleColor).Encode());
                    Check(copy.CommandId == NetPlacementCommand.Id && copy.HasNativeCourse == native &&
                          copy.CreationFlags == flags && copy.HasCustomColor == hasColor &&
                          (!hasColor || copy.CustomColor.Equals(SampleColor)),
                        "NetPlacementCommand round-trip failed.");
                }
                CheckColorWire("NetPlacement(" + native + ")",
                    SampleNetPlacement(native, 0u, false, default(VisualColorSet)).Encode(),
                    SampleNetPlacement(native, 0u, true, SampleColor).Encode(),
                    b => NetPlacementCommand.Decode(b),
                    bad => () => SampleNetPlacement(native, 0u, true, bad).Encode());
            }
            byte[] badFlag = SampleNetPlacement(true, 0x200000u, false, default(VisualColorSet)).Encode();
            Reject(() => NetPlacementCommand.Decode(badFlag), "NetPlacement rejects unknown flag 0x200000");
        }

        private static NetPlacementCommand SampleNetPlacement(bool native, uint flags, bool hasColor, VisualColorSet color) =>
            new NetPlacementCommand
            {
                OperationId = 42L, CourseCount = 1, HasNativeCourse = native, PrefabName = "FencePrefab",
                Bx = 3f, Cx = 7f, Dx = 10f, Length = 10f, RandomSeed = 123, CreationFlags = flags,
                FixedIndex = -1, PinProfile = !native, HasCustomColor = hasColor, CustomColor = color,
                Start = new NetEndpointIntent { Kind = NetEndpointTargetKind.Free, RotW = 1f, ParentMesh = -1 },
                End = new NetEndpointIntent { Kind = NetEndpointTargetKind.Free, PosX = 10f, RotW = 1f, ParentMesh = -1 },
            };

        private static void CheckNetReplaceCommand()
        {
            foreach (bool hasColor in new[] { false, true })
            {
                var cmd = new NetReplaceCommand
                {
                    PrefabName = "ParkFencePrefab", Dx = 10f, OldDx = 10f, ExactGeometry = true,
                    HasCustomColor = hasColor, CustomColor = SampleColor,
                };
                NetReplaceCommand copy = NetReplaceCommand.Decode(cmd.Encode());
                Check(copy.CommandId == NetReplaceCommand.Id && copy.ExactGeometry &&
                      copy.HasCustomColor == hasColor && (!hasColor || copy.CustomColor.Equals(SampleColor)),
                    "NetReplaceCommand round-trip failed.");
            }
            CheckColorWire("NetReplace",
                new NetReplaceCommand { PrefabName = "ParkFencePrefab", HasCustomColor = false }.Encode(),
                new NetReplaceCommand { PrefabName = "ParkFencePrefab", HasCustomColor = true, CustomColor = SampleColor }.Encode(),
                b => NetReplaceCommand.Decode(b),
                bad => () => new NetReplaceCommand { PrefabName = "ParkFencePrefab", HasCustomColor = true, CustomColor = bad }.Encode());
        }

        private static void CheckObjectToolOperationCommand()
        {
            for (byte layer = 0; layer <= 2; layer++)
                foreach (bool hasNetColor in new[] { false, true })
                {
                    byte colorVar = (byte)(layer * 17);
                    ObjectToolOperationCommand copy = ObjectToolOperationCommand.Decode(
                        SampleObjectOp(0x100000u, colorVar, layer, hasNetColor, SampleColor).Encode());
                    Check(copy.CommandId == ObjectToolOperationCommand.Id && copy.Definitions.Length == 3 &&
                          copy.Definitions[0].CreationFlags == 0x100000u &&
                          copy.Definitions[0].Object.ColorVariationNumber == colorVar &&
                          copy.Definitions[1].AreaSurfaceLayer == layer &&
                          copy.Definitions[2].HasNetCustomColor == hasNetColor &&
                          (!hasNetColor || copy.Definitions[2].NetCustomColor.Equals(SampleColor)),
                        "ObjectToolOperationCommand round-trip failed.");
                }

            byte[] unknownRoot = SampleObjectOp(0x200000u, 1, 1, false, default(VisualColorSet)).Encode();
            Reject(() => ObjectToolOperationCommand.Decode(unknownRoot), "ObjectTool rejects rooted flag 0x200000");

            byte[] validStamp = SampleStampOp(0x80000u).Encode();
            ObjectToolOperationCommand stampCopy = ObjectToolOperationCommand.Decode(validStamp);
            Check(stampCopy.IsAssetStamp && stampCopy.Definitions[0].CreationFlags == 0x80000u, "AssetStamp round-trip failed.");
            foreach (uint badStampFlag in new[] { 0x80000u | 0x100000u, 0x80000u | 0x200000u })
            {
                Reject(() => SampleStampOp(badStampFlag).Encode(), "AssetStamp Encode rejects unsafe flag");
                Reject(() => ObjectToolOperationCommand.Decode(PatchInt(validStamp, 0x80000, unchecked((int)badStampFlag))),
                    "AssetStamp Decode rejects unsafe flag");
            }

            CheckLayerWire("ObjectToolAreaLayer",
                SampleObjectOp(0u, 5, 0, false, default(VisualColorSet)).Encode(),
                SampleObjectOp(0u, 5, 1, false, default(VisualColorSet)).Encode(),
                b => ObjectToolOperationCommand.Decode(b),
                () => SampleObjectOp(0u, 5, 3, false, default(VisualColorSet)).Encode());
            CheckColorWire("ObjectToolNetColor",
                SampleObjectOp(0u, 5, 1, false, default(VisualColorSet)).Encode(),
                SampleObjectOp(0u, 5, 1, true, SampleColor).Encode(),
                b => ObjectToolOperationCommand.Decode(b),
                bad => () => SampleObjectOp(0u, 5, 1, true, bad).Encode());
        }

        private static ObjectToolOperationCommand SampleObjectOp(uint flags, byte colorVar, byte layer, bool hasColor, VisualColorSet color) =>
            new ObjectToolOperationCommand
            {
                OperationId = 77L, RootIndex = 0,
                Definitions = new[]
                {
                    new ObjectToolDefinitionIntent
                    {
                        Kind = ObjectToolDefinitionKind.Object, PrefabName = "ParkBuilding", CreationFlags = flags,
                        Object = new ObjectDefinitionIntent { ScaleX = 1f, ScaleY = 1f, ScaleZ = 1f, RotW = 1f, LocalRotW = 1f, ParentMesh = -1, GroupIndex = -1, PrefabSubIndex = -1, ColorVariationNumber = colorVar },
                    },
                    new ObjectToolDefinitionIntent
                    {
                        Kind = ObjectToolDefinitionKind.Area, PrefabName = "ParkArea", AreaSurfaceLayer = layer,
                        AreaNodes = new[] { new ObjectAreaNodeIntent(), new ObjectAreaNodeIntent { X = 4f }, new ObjectAreaNodeIntent { X = 4f, Z = 4f } },
                    },
                    new ObjectToolDefinitionIntent
                    {
                        Kind = ObjectToolDefinitionKind.NetCourse, PrefabName = "ParkFence", HasNetCustomColor = hasColor, NetCustomColor = color,
                        NetCourse = new ObjectNetCourseIntent { Start = new ObjectCoursePositionIntent { RotW = 1f, ParentMesh = -1 }, End = new ObjectCoursePositionIntent { PosX = 8f, RotW = 1f, ParentMesh = -1 }, Dx = 8f, Length = 8f, FixedIndex = -1 },
                    },
                },
            };

        private static ObjectToolOperationCommand SampleStampOp(uint netFlags) =>
            new ObjectToolOperationCommand
            {
                OperationId = 88L, RootIndex = ObjectToolOperationCommand.AssetStampRootIndex, AssetStampPrefabName = "ParkStamp",
                Definitions = new[]
                {
                    new ObjectToolDefinitionIntent
                    {
                        Kind = ObjectToolDefinitionKind.NetCourse, PrefabName = "StampPath", CreationFlags = netFlags,
                        NetCourse = new ObjectNetCourseIntent { Start = new ObjectCoursePositionIntent { RotW = 1f, ParentMesh = -1 }, End = new ObjectCoursePositionIntent { PosX = 10f, RotW = 1f, ParentMesh = -1 }, Dx = 10f, Length = 10f, FixedIndex = -1 },
                    },
                },
            };

        private static void CheckServiceDistrictAssignmentCommand()
        {
            Check(ServiceDistrictAssignmentCommand.Id == 35, "ServiceDistrictAssignmentCommand.Id must be 35.");
            foreach (bool isOverlay in new[] { false, true })
            {
                ServiceDistrictAssignmentCommand clear = ServiceDistrictAssignmentCommand.Decode(
                    new ServiceDistrictAssignmentCommand { IsOverlay = isOverlay, BuildingPrefabName = "Gate", BuildingX = 100f, BuildingY = 12f, BuildingZ = -200f }.Encode());
                var targets = new[]
                {
                    new ServiceDistrictTarget { PrefabName = isOverlay ? "LeisureD" : "CityD", AnchorX = 10f, AnchorY = 2f, AnchorZ = 30f },
                    new ServiceDistrictTarget { PrefabName = "D2", AnchorX = -40f, AnchorY = 5f, AnchorZ = -60f },
                };
                ServiceDistrictAssignmentCommand multi = ServiceDistrictAssignmentCommand.Decode(
                    new ServiceDistrictAssignmentCommand { IsOverlay = isOverlay, BuildingPrefabName = "Svc", BuildingX = -50.5f, BuildingY = 3.25f, BuildingZ = 75.75f, Districts = targets }.Encode());
                Check(clear.CommandId == 35 && clear.IsOverlay == isOverlay && clear.Districts.Length == 0 &&
                      multi.IsOverlay == isOverlay && multi.Districts.Length == 2 && multi.Districts[1].AnchorZ == -60f,
                    "ServiceDistrictAssignmentCommand round-trip failed.");
            }

            var tooMany = new ServiceDistrictTarget[ServiceDistrictAssignmentCommand.MaxDistricts + 1];
            for (int i = 0; i < tooMany.Length; i++) tooMany[i] = new ServiceDistrictTarget { PrefabName = "D_" + i };
            Reject(() => new ServiceDistrictAssignmentCommand { BuildingPrefabName = "G", Districts = tooMany }.Encode(), "ServiceDistrict Encode rejects > MaxDistricts");
            Reject(() => ServiceDistrictAssignmentCommand.Decode(RawServiceDistrict(1, "G", 0f, tooMany)), "ServiceDistrict Decode rejects > MaxDistricts");

            foreach (float badCoord in new[] { float.NaN, float.PositiveInfinity, WireGuard.MaxCoordinate + 1f })
            {
                var badTarget = new[] { new ServiceDistrictTarget { PrefabName = "D1", AnchorZ = badCoord } };
                Reject(() => new ServiceDistrictAssignmentCommand { BuildingPrefabName = "G", BuildingX = badCoord }.Encode(), "ServiceDistrict Encode rejects building coord");
                Reject(() => ServiceDistrictAssignmentCommand.Decode(RawServiceDistrict(0, "G", badCoord)), "ServiceDistrict Decode rejects building coord");
                Reject(() => new ServiceDistrictAssignmentCommand { BuildingPrefabName = "G", Districts = badTarget }.Encode(), "ServiceDistrict Encode rejects target coord");
                Reject(() => ServiceDistrictAssignmentCommand.Decode(RawServiceDistrict(0, "G", 0f, badTarget)), "ServiceDistrict Decode rejects target coord");
            }
            foreach (string badName in new[] { "", "Bad\nName", new string('A', WireGuard.MaxNameLength + 1) })
            {
                var badTarget = new[] { new ServiceDistrictTarget { PrefabName = badName } };
                Reject(() => new ServiceDistrictAssignmentCommand { BuildingPrefabName = badName }.Encode(), "ServiceDistrict Encode rejects building name");
                Reject(() => ServiceDistrictAssignmentCommand.Decode(RawServiceDistrict(0, badName, 0f)), "ServiceDistrict Decode rejects building name");
                Reject(() => new ServiceDistrictAssignmentCommand { BuildingPrefabName = "G", Districts = badTarget }.Encode(), "ServiceDistrict Encode rejects district name");
                Reject(() => ServiceDistrictAssignmentCommand.Decode(RawServiceDistrict(0, "G", 0f, badTarget)), "ServiceDistrict Decode rejects district name");
            }

            byte[] rawValid = RawServiceDistrict(1, "G", 1f);
            Check(ServiceDistrictAssignmentCommand.Decode(rawValid).IsOverlay, "Raw ServiceDistrict baseline failed.");
            Reject(() => ServiceDistrictAssignmentCommand.Decode(RawServiceDistrict(2, "G", 1f)), "ServiceDistrict Decode rejects non-strict bool");
            Reject(() => ServiceDistrictAssignmentCommand.Decode(AppendByte(rawValid, 0x01)), "ServiceDistrict Decode rejects trailing bytes");
        }

        private static byte[] RawServiceDistrict(byte isOverlay, string bldg, float bx, params ServiceDistrictTarget[] targets)
        {
            var w = new NetworkWriter();
            w.WriteByte(isOverlay); w.WriteString(bldg); w.WriteFloat(bx); w.WriteFloat(0f); w.WriteFloat(0f);
            w.WriteShort((short)targets.Length);
            for (int i = 0; i < targets.Length; i++)
            {
                w.WriteString(targets[i].PrefabName);
                w.WriteFloat(targets[i].AnchorX); w.WriteFloat(targets[i].AnchorY); w.WriteFloat(targets[i].AnchorZ);
            }
            return w.ToArray();
        }

        private static void CheckLeisureProgressionSnapshot()
        {
            Check(LeisureProgressionSnapshot.Read(new NetworkReader(WriteSnapshot(new LeisureProgressionSnapshot().Write))).Entries.Count == 0,
                "LeisureProgression empty round-trip failed.");
            var pop = new LeisureProgressionSnapshot();
            pop.Entries.Add(new LeisureProgressionEntry { LeisureType = 0, AchievedLevel = 0, TotalExperience = 0u });
            pop.Entries.Add(new LeisureProgressionEntry { LeisureType = 4, AchievedLevel = 5, TotalExperience = 1500u });
            pop.Entries.Add(new LeisureProgressionEntry { LeisureType = 14, AchievedLevel = LeisureProgressionSnapshot.MaxAchievedLevel, TotalExperience = uint.MaxValue });
            byte[] popBytes = WriteSnapshot(pop.Write);
            LeisureProgressionSnapshot copy = LeisureProgressionSnapshot.Read(new NetworkReader(popBytes));
            Check(copy.Entries.Count == 3 && copy.Entries[1].AchievedLevel == 5 && copy.Entries[1].TotalExperience == 1500u &&
                  copy.Entries[2].LeisureType == 14 && copy.Entries[2].AchievedLevel == 100 && copy.Entries[2].TotalExperience == uint.MaxValue,
                "LeisureProgression round-trip failed.");

            RejectProgression("duplicate LeisureType", new LeisureProgressionEntry { LeisureType = 3, AchievedLevel = 1 }, new LeisureProgressionEntry { LeisureType = 3, AchievedLevel = 2 });
            foreach (byte badType in new byte[] { 15, 255 }) RejectProgression("LeisureType=" + badType, new LeisureProgressionEntry { LeisureType = badType, AchievedLevel = 1 });
            foreach (int badLvl in new[] { -1, 101 }) RejectProgression("AchievedLevel=" + badLvl, new LeisureProgressionEntry { LeisureType = 1, AchievedLevel = badLvl });
            Reject(() => LeisureProgressionSnapshot.Read(new NetworkReader(AppendByte(popBytes, 0x01))), "LeisureProgression rejects trailing bytes");
        }

        private static void RejectProgression(string label, params LeisureProgressionEntry[] entries)
        {
            var s = new LeisureProgressionSnapshot();
            for (int i = 0; i < entries.Length; i++) s.Entries.Add(entries[i]);
            Reject(() => s.Write(new NetworkWriter()), "LeisureProgression Write rejects " + label);
            var w = new NetworkWriter();
            w.WriteShort((short)entries.Length);
            for (int i = 0; i < entries.Length; i++) { w.WriteByte(entries[i].LeisureType); w.WriteInt(entries[i].AchievedLevel); w.WriteInt(unchecked((int)entries[i].TotalExperience)); }
            Reject(() => LeisureProgressionSnapshot.Read(new NetworkReader(w.ToArray())), "LeisureProgression Read rejects " + label);
        }

        private static void CheckLeisureDistrictSnapshot()
        {
            Check(LeisureDistrictSnapshot.Read(new NetworkReader(WriteSnapshot(new LeisureDistrictSnapshot().Write))).Parks.Count == 0,
                "LeisureDistrict empty round-trip failed.");
            var s = new LeisureDistrictSnapshot();
            s.Parks.Add(new LeisureDistrictRecord
            {
                PrefabName = "BotanicalPark", AnchorX = 123.5f, AnchorZ = -456.25f, TicketRevenue = 800, StaffExpense = 300, MaintenanceExpense = 150, LandValueUpkeep = 50,
                Experience = new[] { new LeisureExperienceEntry { LeisureType = 0, Count = 10u }, new LeisureExperienceEntry { LeisureType = 14, Count = 250u } },
            });
            s.Parks.Add(new LeisureDistrictRecord
            {
                PrefabName = "ZooPark", AnchorX = -999f, AnchorZ = 42.5f, StaffExpense = 500, MaintenanceExpense = 250, LandValueUpkeep = 100, ParkClosed = true,
                HasStatistic = true, Visitors = 320, Capacity = 500, Revenue = 2400, MaintenancePercentage = 95, StatFrame = 987654u,
                AverageRating = 4.25f, AverageRawPoints = 82.5f, AverageEffectivePoints = 78.75f,
            });
            byte[] encoded = WriteSnapshot(s.Write);
            LeisureDistrictSnapshot d = LeisureDistrictSnapshot.Read(new NetworkReader(encoded));
            Check(d.Parks.Count == 2 && !d.Parks[0].HasStatistic && d.Parks[0].Experience[1].Count == 250u &&
                  d.Parks[1].ParkClosed && d.Parks[1].HasStatistic && d.Parks[1].Visitors == 320 && d.Parks[1].StatFrame == 987654u &&
                  d.Parks[1].AverageRating == 4.25f && d.Parks[1].AverageEffectivePoints == 78.75f,
                "LeisureDistrict round-trip failed.");

            LeisureDistrictRecord statPark = s.Parks[1];
            Check(LeisureDistrictSnapshot.Read(new NetworkReader(RawLeisureDistrict(new[] { statPark }, 0, 1, 1, statPark.AverageRating))).Parks.Count == 1,
                "Raw LeisureDistrict baseline failed.");
            RejectDistrict("duplicate experience", new LeisureDistrictRecord { PrefabName = "A", Experience = new[] { new LeisureExperienceEntry { LeisureType = 2, Count = 1u }, new LeisureExperienceEntry { LeisureType = 2, Count = 2u } } });
            RejectDistrict("NaN rating", new LeisureDistrictRecord { PrefabName = "A", HasStatistic = true, AverageRating = float.NaN });

            var overParks = new LeisureDistrictRecord[LeisureDistrictSnapshot.MaxParks + 1];
            for (int i = 0; i < overParks.Length; i++) overParks[i] = new LeisureDistrictRecord { PrefabName = "P_" + i };
            RejectDistrict("> MaxParks", overParks);

            var overExp = new LeisureExperienceEntry[LeisureDistrictSnapshot.MaxExperiencePerPark + 1];
            for (int i = 0; i < overExp.Length; i++) overExp[i] = new LeisureExperienceEntry { LeisureType = (byte)(i % 15), Count = 1u };
            RejectDistrict("> MaxExperiencePerPark", new LeisureDistrictRecord { PrefabName = "A", Experience = overExp });

            Reject(() => LeisureDistrictSnapshot.Read(new NetworkReader(RawLeisureDistrict(new[] { statPark }, 2, 1, 1, 4f))), "LeisureDistrict Read rejects ParkClosed=2");
            Reject(() => LeisureDistrictSnapshot.Read(new NetworkReader(RawLeisureDistrict(new[] { statPark }, 0, 1, 2, 4f))), "LeisureDistrict Read rejects HasStatistic=2");
            Reject(() => LeisureDistrictSnapshot.Read(new NetworkReader(AppendByte(encoded, 0x01))), "LeisureDistrict Read rejects trailing bytes");
        }

        private static void RejectDistrict(string label, params LeisureDistrictRecord[] parks)
        {
            var s = new LeisureDistrictSnapshot();
            for (int i = 0; i < parks.Length; i++) s.Parks.Add(parks[i]);
            Reject(() => s.Write(new NetworkWriter()), "LeisureDistrict Write rejects " + label);
            byte writeStats = parks.Length > 0 && parks[0].HasStatistic ? (byte)1 : (byte)0;
            float rating = parks.Length > 0 ? parks[0].AverageRating : 0f;
            Reject(() => LeisureDistrictSnapshot.Read(new NetworkReader(RawLeisureDistrict(parks, 0, writeStats, writeStats, rating))),
                "LeisureDistrict Read rejects " + label);
        }

        private static byte[] RawLeisureDistrict(LeisureDistrictRecord[] parks, byte rawClosed, byte writeStats, byte rawHasStat, float rating)
        {
            var w = new NetworkWriter();
            w.WriteShort((short)parks.Length);
            for (int i = 0; i < parks.Length; i++)
            {
                LeisureDistrictRecord p = parks[i];
                w.WriteString(p.PrefabName); w.WriteFloat(p.AnchorX); w.WriteFloat(p.AnchorZ);
                w.WriteInt(p.TicketRevenue); w.WriteInt(p.StaffExpense); w.WriteInt(p.MaintenanceExpense); w.WriteInt(p.LandValueUpkeep);
                w.WriteByte(rawClosed);
                LeisureExperienceEntry[] exp = p.Experience ?? new LeisureExperienceEntry[0];
                w.WriteShort((short)exp.Length);
                for (int e = 0; e < exp.Length; e++) { w.WriteByte(exp[e].LeisureType); w.WriteInt(unchecked((int)exp[e].Count)); }
                w.WriteByte(rawHasStat);
                if (writeStats != 0)
                {
                    w.WriteInt(p.Visitors); w.WriteInt(p.Capacity); w.WriteInt(p.Revenue); w.WriteInt(p.MaintenancePercentage);
                    w.WriteInt(unchecked((int)p.StatFrame)); w.WriteFloat(rating); w.WriteFloat(p.AverageRawPoints); w.WriteFloat(p.AverageEffectivePoints);
                }
            }
            return w.ToArray();
        }

        private static void CheckLayerWire(string name, byte[] layer0, byte[] layer1, Action<byte[]> decode, Action encodeBadLayer)
        {
            int offset = FirstDiffIndex(layer0, layer1);
            Check(layer0.Length == layer1.Length && layer0[offset] == 0 && layer1[offset] == 1, name + " SurfaceLayer offset mismatch.");
            Reject(() => decode(WithByte(layer0, offset, 3)), name + " Decode rejects SurfaceLayer=3");
            Reject(() => decode(AppendByte(layer0, 0x00)), name + " Decode rejects trailing bytes");
            Reject(encodeBadLayer, name + " Encode rejects SurfaceLayer=3");
        }

        private static void CheckColorWire(string name, byte[] noColor, byte[] withColor, Action<byte[]> decode, Func<VisualColorSet, Action> encodeWithColor)
        {
            int boolOffset = FirstDiffIndex(noColor, withColor);
            Check(withColor.Length == noColor.Length + 48 && noColor[boolOffset] == 0 && withColor[boolOffset] == 1 &&
                  BitConverter.ToSingle(withColor, boolOffset + 1) == SampleColor.R0, name + " color offset mismatch.");
            foreach (float bad in new[] { -0.05f, 1.05f, float.NaN })
            {
                VisualColorSet badColor = SampleColor;
                badColor.R0 = bad;
                Reject(encodeWithColor(badColor), name + " Encode rejects channel=" + bad);
                Reject(() => decode(WithFloat(withColor, boolOffset + 1, bad)), name + " Decode rejects wire channel=" + bad);
            }
            Reject(() => decode(WithByte(noColor, boolOffset, 2)), name + " Decode rejects non-strict bool");
            Reject(() => decode(AppendByte(withColor, 0x01)), name + " Decode rejects trailing bytes");
        }

        private static int FirstDiffIndex(byte[] a, byte[] b)
        {
            int len = a.Length < b.Length ? a.Length : b.Length;
            for (int i = 0; i < len; i++) if (a[i] != b[i]) return i;
            throw new Exception("Expected byte arrays to differ before common length " + len + ".");
        }

        private static byte[] WriteSnapshot(Action<NetworkWriter> write) { var w = new NetworkWriter(); write(w); return w.ToArray(); }
        private static byte[] WithByte(byte[] src, int offset, byte value) { byte[] copy = (byte[])src.Clone(); copy[offset] = value; return copy; }
        private static byte[] WithFloat(byte[] src, int offset, float value) { byte[] copy = (byte[])src.Clone(); Buffer.BlockCopy(BitConverter.GetBytes(value), 0, copy, offset, 4); return copy; }
        private static byte[] AppendByte(byte[] src, byte extra) { byte[] copy = new byte[src.Length + 1]; Buffer.BlockCopy(src, 0, copy, 0, src.Length); copy[src.Length] = extra; return copy; }

        private static byte[] PatchInt(byte[] src, int oldVal, int newVal)
        {
            byte[] find = BitConverter.GetBytes(oldVal), replace = BitConverter.GetBytes(newVal), copy = (byte[])src.Clone();
            int matches = 0;
            for (int i = 0; i <= copy.Length - 4; i++)
                if (copy[i] == find[0] && copy[i + 1] == find[1] && copy[i + 2] == find[2] && copy[i + 3] == find[3])
                {
                    Buffer.BlockCopy(replace, 0, copy, i, 4);
                    matches++;
                }
            Check(matches == 1, "Expected 1 int patch match, found " + matches + ".");
            return copy;
        }

        private static void Check(bool cond, string msg) { if (!cond) throw new Exception(msg); }
        private static void Reject(Action action, string label) { try { action(); } catch (ProtocolException) { return; } throw new Exception("Expected ProtocolException: " + label); }
    }
}
