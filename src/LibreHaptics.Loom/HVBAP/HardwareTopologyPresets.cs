using System;
using System.Collections.Generic;
using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;

namespace LibreHaptics.Loom.HVBAP
{
    /// <summary>
    /// Single Source of Truth for canonical haptic hardware actuator topologies in TCS coordinates.
    /// Shared across Loom, HAL, Creator 3D viewport overlays, legacy converters, CLI, and MCP.
    /// </summary>
    public static class HardwareTopologyPresets
    {
        public static readonly float[] Torso4x5ColsX = { -0.75f, -0.25f, 0.25f, 0.75f };
        public static readonly float[] Torso4x5RowsY = { 0.80f, 0.40f, 0.00f, -0.40f, -0.80f };

        public static readonly float[] Torso2x4ColsX = { -0.75f, -0.25f, 0.25f, 0.75f };
        public static readonly float[] Torso2x4RowsY = { 0.45f, -0.45f };

        public static readonly float[] TactalColsX = { -0.60f, -0.36f, -0.12f, 0.12f, 0.36f, 0.60f };
        public const float TactalY = 1.35f;
        public const float TactalZ = 1.0f;

        public const float TrueGearArmEmsX = 1.40f;
        public const float TrueGearArmEmsY = 0.35f;
        public const float TrueGearArmEmsZ = 0.25f;

        public const float TactosyArmX = 1.40f;
        public static readonly float[] TactosyArmRowsY = { 0.45f, 0.35f, 0.25f };
        public const float TactosyArmZ = 0.25f;
        public const float Tactosy2InnerZ = 0.30f;
        public const float Tactosy2OuterZ = 0.20f;

        public static readonly IReadOnlyList<string> AllOverlayIds = new[]
        {
            "bhaptics_x40",
            "bhaptics_x16",
            "owo_skin",
            "bhaptics_tactal",
            "bhaptics_tactosy_arms",
            "bhaptics_tactosy_hands",
            "bhaptics_tactosy_feet",
            "forcetube_stock",
            "truegear_vest",
        };

        /// <summary>
        /// Resolves an overlay identifier (with common aliases) into canonical TCS actuator definitions.
        /// </summary>
        public static List<ActuatorDefinition> CreateById(string overlayId)
        {
            string normalized = overlayId?.Trim().ToLowerInvariant() ?? string.Empty;
            return normalized switch
            {
                "bhaptics_x40" or "x40" => CreateBhapticsX40(),
                "bhaptics_x16" or "x16" => CreateBhapticsX16(),
                "owo_skin" or "owo" => CreateOwoSkin(),
                "bhaptics_tactal" or "tactal" => CreateBhapticsTactal(),
                "bhaptics_tactosy_arms" or "tactosy_arms" => CreateBhapticsTactosyArms(),
                "bhaptics_tactosy_hands" or "tactosy_hands" => CreateBhapticsTactosyHands(),
                "bhaptics_tactosy_feet" or "tactosy_feet" => CreateBhapticsTactosyFeet(),
                "forcetube_stock" or "forcetube" => CreateForceTubeStock(),
                "truegear_vest" or "truegear" => CreateTrueGearVest(),
                _ => CreateBhapticsX40(),
            };
        }

        /// <summary>
        /// bHaptics TactSuit X40: 40 actuators (20 front 4x5 grid at Z=+1.0, 20 back 4x5 grid at Z=-1.0).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsX40()
        {
            var list = new List<ActuatorDefinition>(40);
            int idx = 0;

            for (int r = 0; r < Torso4x5RowsY.Length; r++)
            {
                for (int c = 0; c < Torso4x5ColsX.Length; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_x40",
                        $"Front_R{r}_C{c}",
                        new Vector3(Torso4x5ColsX[c], Torso4x5RowsY[r], 1.0f),
                        LH_ZoneHint.Torso,
                        isFront: true,
                        isEms: false));
                }
            }

            for (int r = 0; r < Torso4x5RowsY.Length; r++)
            {
                for (int c = 0; c < Torso4x5ColsX.Length; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_x40",
                        $"Back_R{r}_C{c}",
                        new Vector3(Torso4x5ColsX[c], Torso4x5RowsY[r], -1.0f),
                        LH_ZoneHint.Torso,
                        isFront: false,
                        isEms: false));
                }
            }

            return list;
        }

        /// <summary>
        /// bHaptics TactSuit X16: 16 actuators (8 front 4x2 grid at Z=+1.0, 8 back 4x2 grid at Z=-1.0).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsX16()
        {
            var list = new List<ActuatorDefinition>(16);
            int idx = 0;

            for (int r = 0; r < Torso2x4RowsY.Length; r++)
            {
                for (int c = 0; c < Torso2x4ColsX.Length; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_x16",
                        $"Front_R{r}_C{c}",
                        new Vector3(Torso2x4ColsX[c], Torso2x4RowsY[r], 1.0f),
                        LH_ZoneHint.Torso,
                        isFront: true,
                        isEms: false));
                }
            }

            for (int r = 0; r < Torso2x4RowsY.Length; r++)
            {
                for (int c = 0; c < Torso2x4ColsX.Length; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_x16",
                        $"Back_R{r}_C{c}",
                        new Vector3(Torso2x4ColsX[c], Torso2x4RowsY[r], -1.0f),
                        LH_ZoneHint.Torso,
                        isFront: false,
                        isEms: false));
                }
            }

            return list;
        }

        /// <summary>
        /// OWO Skin: 10 EMS electrode zones delegated to <see cref="TcsCoordinateSystem.GetOwoMuscleCoordinates"/>.
        /// </summary>
        public static List<ActuatorDefinition> CreateOwoSkin()
        {
            string[] names =
            {
                "Pectoral_R", "Pectoral_L",
                "Abdominal_R", "Abdominal_L",
                "Arm_R", "Arm_L",
                "Dorsal_R", "Dorsal_L",
                "Lumbar_R", "Lumbar_L"
            };

            var list = new List<ActuatorDefinition>(10);
            for (int i = 0; i < 10; i++)
            {
                var (pos, zone) = TcsCoordinateSystem.GetOwoMuscleCoordinates(i);
                list.Add(new ActuatorDefinition(
                    i,
                    "owo_skin",
                    names[i],
                    pos.ToSystemVector3(),
                    zone,
                    isFront: pos.Z >= 0f,
                    isEms: true));
            }

            return list;
        }

        /// <summary>
        /// bHaptics Tactal: 6 forehead ERM motors arranged along the canonical eyebrow arc (Y=1.35, Z=1.0).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactal()
        {
            var list = new List<ActuatorDefinition>(TactalColsX.Length);
            for (int i = 0; i < TactalColsX.Length; i++)
            {
                list.Add(new ActuatorDefinition(
                    i,
                    "bhaptics_tactal",
                    $"Tactal_{i}",
                    new Vector3(TactalColsX[i], TactalY, TactalZ),
                    LH_ZoneHint.Head,
                    isFront: true,
                    isEms: false));
            }
            return list;
        }

        /// <summary>
        /// Single-arm topology for 3-motor bHaptics Tactosy / TactSleeve bands (left or right forearm).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyArm(bool isLeft)
        {
            float x = isLeft ? -TactosyArmX : TactosyArmX;
            var zone = isLeft ? LH_ZoneHint.ArmLeft : LH_ZoneHint.ArmRight;
            string deviceId = isLeft ? "bhaptics_tactosy_left" : "bhaptics_tactosy_right";
            string prefix = isLeft ? "Tactosy_L" : "Tactosy_R";

            return new List<ActuatorDefinition>(3)
            {
                new(0, deviceId, $"{prefix}_Upper", new Vector3(x, TactosyArmRowsY[0], TactosyArmZ), zone, isFront: true, isEms: false),
                new(1, deviceId, $"{prefix}_Mid",   new Vector3(x, TactosyArmRowsY[1], TactosyArmZ), zone, isFront: true, isEms: false),
                new(2, deviceId, $"{prefix}_Lower", new Vector3(x, TactosyArmRowsY[2], TactosyArmZ), zone, isFront: true, isEms: false),
            };
        }

        /// <summary>
        /// Single-arm topology for 6-motor bHaptics Tactosy2 for Arms (2 columns x 3 rows on left or right forearm).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosy2Arm(bool isLeft)
        {
            float baseX = isLeft ? -TactosyArmX : TactosyArmX;
            var zone = isLeft ? LH_ZoneHint.ArmLeft : LH_ZoneHint.ArmRight;
            string deviceId = isLeft ? "bhaptics_tactosy2_left" : "bhaptics_tactosy2_right";
            string prefix = isLeft ? "Tactosy2_L" : "Tactosy2_R";

            return new List<ActuatorDefinition>(6)
            {
                new(0, deviceId, $"{prefix}_Upper_Inner", new Vector3(baseX, TactosyArmRowsY[0], Tactosy2InnerZ), zone, isFront: true, isEms: false),
                new(1, deviceId, $"{prefix}_Upper_Outer", new Vector3(baseX, TactosyArmRowsY[0], Tactosy2OuterZ), zone, isFront: true, isEms: false),
                new(2, deviceId, $"{prefix}_Mid_Inner",   new Vector3(baseX, TactosyArmRowsY[1], Tactosy2InnerZ), zone, isFront: true, isEms: false),
                new(3, deviceId, $"{prefix}_Mid_Outer",   new Vector3(baseX, TactosyArmRowsY[1], Tactosy2OuterZ), zone, isFront: true, isEms: false),
                new(4, deviceId, $"{prefix}_Lower_Inner", new Vector3(baseX, TactosyArmRowsY[2], Tactosy2InnerZ), zone, isFront: true, isEms: false),
                new(5, deviceId, $"{prefix}_Lower_Outer", new Vector3(baseX, TactosyArmRowsY[2], Tactosy2OuterZ), zone, isFront: true, isEms: false),
            };
        }

        /// <summary>
        /// Combined bHaptics Tactosy2 Arms overlay: 6 motors on each forearm (R/L, inner/outer Z) for viewport/editor previews.
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyArms()
        {
            var list = new List<ActuatorDefinition>(12);
            int idx = 0;
            foreach (bool isLeft in new[] { false, true })
            {
                float armX = isLeft ? -TactosyArmX : TactosyArmX;
                LH_ZoneHint zone = isLeft ? LH_ZoneHint.ArmLeft : LH_ZoneHint.ArmRight;
                string tag = isLeft ? "L" : "R";
                for (int r = 0; r < TactosyArmRowsY.Length; r++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_tactosy_arms",
                        $"TactosyArm_{tag}_F{r}",
                        new Vector3(armX, TactosyArmRowsY[r], Tactosy2InnerZ),
                        zone,
                        isFront: true,
                        isEms: false));
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_tactosy_arms",
                        $"TactosyArm_{tag}_B{r}",
                        new Vector3(armX, TactosyArmRowsY[r], Tactosy2OuterZ),
                        zone,
                        isFront: true,
                        isEms: false));
                }
            }
            return list;
        }

        /// <summary>
        /// bHaptics Tactosy Hands: 3 actuators per left/right hand glove.
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyHands()
        {
            var list = new List<ActuatorDefinition>(6);
            int idx = 0;
            foreach (float side in new[] { 1.0f, -1.0f })
            {
                LH_ZoneHint zone = side > 0 ? LH_ZoneHint.HandRight : LH_ZoneHint.HandLeft;
                string tag = side > 0 ? "R" : "L";
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_hands", $"TactosyHand_{tag}_Palm",
                    new Vector3(side * 1.80f, 0.10f, 0.30f), zone, isFront: true));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_hands", $"TactosyHand_{tag}_Back",
                    new Vector3(side * 1.80f, 0.10f, -0.05f), zone, isFront: false));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_hands", $"TactosyHand_{tag}_Wrist",
                    new Vector3(side * 1.70f, 0.12f, 0.10f), zone, isFront: true));
            }
            return list;
        }

        /// <summary>
        /// bHaptics Tactosy Feet: 3 actuators per left/right foot strap.
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyFeet()
        {
            var list = new List<ActuatorDefinition>(6);
            int idx = 0;
            foreach (float side in new[] { 1.0f, -1.0f })
            {
                string tag = side > 0 ? "R" : "L";
                float x = side * 0.33f;
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_feet", $"TactosyFoot_{tag}_Toe",
                    new Vector3(x, -1.70f, 0.25f), LH_ZoneHint.Feet, isFront: true));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_feet", $"TactosyFoot_{tag}_Heel",
                    new Vector3(x, -1.70f, -0.25f), LH_ZoneHint.Feet, isFront: false));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_feet", $"TactosyFoot_{tag}_Ankle",
                    new Vector3(x, -1.58f, 0.0f), LH_ZoneHint.Feet, isFront: true));
            }
            return list;
        }

        /// <summary>
        /// ForceTube VR rifle stock: 2 kick actuators at left/right hand height.
        /// </summary>
        public static List<ActuatorDefinition> CreateForceTubeStock()
        {
            return new List<ActuatorDefinition>
            {
                new(0, "forcetube_stock", "Stock_R",
                    new Vector3(1.75f, 0.10f, 0.30f), LH_ZoneHint.HandRight, isFront: true),
                new(1, "forcetube_stock", "Stock_L",
                    new Vector3(-1.75f, 0.10f, 0.30f), LH_ZoneHint.HandLeft, isFront: true),
            };
        }

        /// <summary>
        /// Hybrid TrueGear Vest (TrueGear v2.1): 40 torso ERM motors (20 front Z=+1.0, 20 back Z=-1.0)
        /// plus 2 independent arm EMS channels (index 40 = Left Arm, index 41 = Right Arm at (+-1.40, 0.35, 0.25)).
        /// </summary>
        public static List<ActuatorDefinition> CreateTrueGearVest()
        {
            var list = new List<ActuatorDefinition>(42);
            int idx = 0;

            for (int r = 0; r < Torso4x5RowsY.Length; r++)
            {
                for (int c = 0; c < Torso4x5ColsX.Length; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "truegear_vest",
                        $"TG_Front_R{r}_C{c}",
                        new Vector3(Torso4x5ColsX[c], Torso4x5RowsY[r], 1.0f),
                        LH_ZoneHint.Torso,
                        isFront: true,
                        isEms: false));
                }
            }

            for (int r = 0; r < Torso4x5RowsY.Length; r++)
            {
                for (int c = 0; c < Torso4x5ColsX.Length; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "truegear_vest",
                        $"TG_Back_R{r}_C{c}",
                        new Vector3(Torso4x5ColsX[c], Torso4x5RowsY[r], -1.0f),
                        LH_ZoneHint.Torso,
                        isFront: false,
                        isEms: false));
                }
            }

            list.Add(new ActuatorDefinition(
                idx++,
                "truegear_vest",
                "TG_EMS_Arm_Left",
                new Vector3(-TrueGearArmEmsX, TrueGearArmEmsY, TrueGearArmEmsZ),
                LH_ZoneHint.ArmLeft,
                isFront: true,
                isEms: true));

            list.Add(new ActuatorDefinition(
                idx,
                "truegear_vest",
                "TG_EMS_Arm_Right",
                new Vector3(TrueGearArmEmsX, TrueGearArmEmsY, TrueGearArmEmsZ),
                LH_ZoneHint.ArmRight,
                isFront: true,
                isEms: true));

            return list;
        }
    }
}
