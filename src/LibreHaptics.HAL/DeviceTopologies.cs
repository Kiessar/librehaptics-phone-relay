using System.Linq;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Runtime HAL topology provider delegating all TCS geometries to the single canonical source
/// <see cref="HardwareTopologyPresets"/>.
/// </summary>
public static class DeviceTopologies
{
    /// <summary>
    /// Topology for bHaptics TactSuit X40 (20 front + 20 back actuators on a 4x5 torso grid).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsX40() =>
        HardwareTopologyPresets.CreateBhapticsX40();

    /// <summary>
    /// Topology for bHaptics TactSuit X16 (8 front + 8 back actuators on a 4x2 torso grid).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsX16() =>
        HardwareTopologyPresets.CreateBhapticsX16();

    /// <summary>
    /// Topology for OWO Skin (10 EMS electrode zones mapped via TcsCoordinateSystem.GetOwoMuscleCoordinates).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateOwoSkin10() =>
        HardwareTopologyPresets.CreateOwoSkin();

    /// <summary>
    /// Default DIY ESP32 topology (16 torso channels matching X16 grid layout).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateDiy16() =>
        HardwareTopologyPresets.CreateBhapticsX16().Select(a => new ActuatorDefinition(
            a.Index,
            "diy_esp32",
            a.Name,
            a.PositionTcs,
            a.Zone,
            a.IsFront,
            isEms: false)).ToList();

    /// <summary>
    /// Hybrid TrueGear Vest topology (TrueGear v2.1): 20 front + 20 back ERM motors
    /// and 2 independent arm EMS channels (index 40 = Left Arm, index 41 = Right Arm).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateTrueGearVest() =>
        HardwareTopologyPresets.CreateTrueGearVest();

    /// <summary>
    /// Topology for 3-motor bHaptics Tactosy / TactSleeve arm bands (left or right forearm).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsTactosyArm(bool isLeft) =>
        HardwareTopologyPresets.CreateBhapticsTactosyArm(isLeft);

    /// <summary>
    /// Topology for 6-motor bHaptics Tactosy2 for Arms (2 columns x 3 rows on left or right forearm).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsTactosy2Arm(bool isLeft) =>
        HardwareTopologyPresets.CreateBhapticsTactosy2Arm(isLeft);

    /// <summary>
    /// Topology for bHaptics Tactal facial interface (6 ERM actuators across the forehead).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsTactal() =>
        HardwareTopologyPresets.CreateBhapticsTactal();
}
