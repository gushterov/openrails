// COPYRIGHT 2026 by the Open Rails project. GNU GPL version 3 or later.
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Reflection;
using Orts.Simulation;
using Orts.Simulation.Physics;
using Orts.Simulation.RollingStocks;
using Orts.Simulation.RollingStocks.SubSystems;
using Orts.Simulation.RollingStocks.SubSystems.Controllers;
using Orts.Simulation.RollingStocks.SubSystems.PowerSupplies;
using Orts.Simulation.RollingStocks.SubSystems.Brakes.MSTS;
using ORTS.Common;
using Xunit;

namespace Tests.Orts.Simulation
{
    public class MultiPositionControllerTests
    {
        static T Uninitialized<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

        static (MultiPositionController controller, MSTSLocomotive locomotive) CreateController(
            ControllerPosition position, float brakePercent, bool automatic = false, float? throttleDecreaseTimeSeconds = null)
        {
            // Exercise the MPC and real notch controller without loading a route or rolling stock.
            var locomotive = Uninitialized<MSTSLocomotive>();
            locomotive.Train = Uninitialized<Train>();
            locomotive.Train.TrainType = Train.TRAINTYPE.PLAYER;
            locomotive.Train.MUDirection = Direction.Forward;
            locomotive.RemoteControlGroup = -1;
            var powerSupply = Uninitialized<ScriptedElectricPowerSupply>();
            powerSupply.MaxThrottlePercent = 100;
            powerSupply.PowerSupplyDynamicBrakePercent = -1;
            locomotive.PowerSupply = powerSupply;
            typeof(MSTSLocomotive).GetProperty(nameof(MSTSLocomotive.DynamicBrakeBlendingPercent))
                .SetValue(locomotive, -1f);
            locomotive.LocalDynamicBrakePercent = brakePercent;
            locomotive.ThrottleController = new MSTSNotchController(new List<MSTSNotch>
            {
                new MSTSNotch(0, true, 0),
            });
            locomotive.DynamicBrakeController = new MSTSNotchController(new List<MSTSNotch>
            {
                new MSTSNotch(0, true, 0),
            });
            locomotive.DynamicBrakeController.SetPercent(Math.Max(brakePercent, 0));
            if (automatic || throttleDecreaseTimeSeconds.HasValue)
            {
                locomotive.CruiseControl = Uninitialized<CruiseControl>();
                locomotive.CruiseControl.SpeedRegulatorMaxForcePercentUnits = true;
                locomotive.CruiseControl.SpeedRegMode = automatic ? CruiseControl.SpeedRegulatorMode.Auto : CruiseControl.SpeedRegulatorMode.Manual;
                locomotive.CruiseControl.CruiseControlLogic = CruiseControl.ControllerCruiseControlLogic.Full;
                locomotive.CruiseControl.ThrottleFullRangeDecreaseTimeSeconds = throttleDecreaseTimeSeconds ?? 6;
            }
            var controller = new MultiPositionController(locomotive);
            controller.PositionsList.Add(new MultiPositionController.Position(position.ToString(), "Default", ""));
            controller.Initialize();
            return (controller, locomotive);
        }

        [Theory]
        [InlineData(ControllerPosition.DynamicBrakeIncrease, 1f / 60)]
        [InlineData(ControllerPosition.DynamicBrakeIncrease, 1f / 120)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast, 1f / 120)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseOrThrottleDecrease, 1f / 120)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseOrThrottleDecreaseFast, 1f / 120)]
        public void ManualBrakeStartsFromOffAndContinuesIncreasing(ControllerPosition position, float elapsedSeconds)
        {
            var (controller, locomotive) = CreateController(position, -1);
            Assert.Equal(-1f, locomotive.DynamicBrakePercent);
            for (int frame = 0; frame < 20; frame++)
            {
                var previousPercent = locomotive.DynamicBrakePercent;
                controller.Update(elapsedSeconds);
                // Publish controller demand on the next simulation update, as UpdateControllers does.
                var savedValue = locomotive.DynamicBrakeController.SavedValue;
                locomotive.LocalDynamicBrakePercent = savedValue > 0 ? savedValue * 100 : -1;
                Assert.True(locomotive.DynamicBrakePercent > Math.Max(previousPercent, 0));
            }
        }

        [Theory]
        [InlineData(ControllerPosition.DynamicBrakeIncrease)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast)]
        public void AutomaticBrakeStartsFromOff(ControllerPosition position)
        {
            var (controller, locomotive) = CreateController(position, -1, true);
            controller.Update(1f / 120);
            Assert.True(locomotive.DynamicBrakeController.CurrentValue > 0);
        }

        [Theory]
        [InlineData(0f)]
        [InlineData(50f)]
        [InlineData(99.9f)]
        [InlineData(100f)]
        public void ManualBrakeIncreasesExistingDemandAndRespectsMaximum(float initialPercent)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.DynamicBrakeIncrease, initialPercent);
            controller.Update(1f / 60);
            Assert.InRange(locomotive.DynamicBrakeController.CurrentValue, initialPercent / 100, 1f);
            if (initialPercent < 100)
                Assert.True(locomotive.DynamicBrakeController.CurrentValue > initialPercent / 100);
        }

        [Theory]
        [InlineData(ControllerPosition.ThrottleDecrease, 30, 15f)]
        [InlineData(ControllerPosition.ThrottleDecrease, 120, 15f)]
        [InlineData(ControllerPosition.ThrottleDecreaseFast, 30, 30f)]
        [InlineData(ControllerPosition.ThrottleDecreaseFast, 120, 30f)]
        public void ManualThrottleDecreaseUsesPercentagePointsPerSecond(ControllerPosition position, int updatesPerSecond, float expectedDecrease)
        {
            var (controller, locomotive) = CreateController(position, -1, false, 6);
            locomotive.ThrottleController.SetPercent(100);
            locomotive.LocalThrottlePercent = 100;
            for (int frame = 0; frame < updatesPerSecond; frame++)
            {
                controller.Update(1f / updatesPerSecond);
                locomotive.LocalThrottlePercent = locomotive.ThrottleController.SavedValue * 100;
            }
            Assert.InRange(locomotive.ThrottlePercent, 100 - expectedDecrease - 0.01f, 100 - expectedDecrease + 0.01f);
        }

        [Theory]
        [InlineData(30, 6f)]
        [InlineData(60, 6f)]
        [InlineData(120, 6f)]
        [InlineData(60, 4f)]
        [InlineData(60, 0f)]
        public void NeutralReducesThrottleOverTimeAndHoldsDynamicBrake(int updatesPerSecond, float decreaseTimeSeconds)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.Neutral, 50, false, decreaseTimeSeconds);
            locomotive.ThrottleController.SetPercent(100);
            locomotive.LocalThrottlePercent = 100;
            for (int frame = 0; frame < updatesPerSecond; frame++)
            {
                controller.Update(1f / updatesPerSecond);
                locomotive.LocalThrottlePercent = locomotive.ThrottleController.SavedValue * 100;
            }
            // Invalid durations use the default six seconds rather than dividing by zero.
            var duration = decreaseTimeSeconds > 0 ? decreaseTimeSeconds : 6;
            Assert.InRange(locomotive.ThrottlePercent, 100 - 100 / duration - 0.01f, 100 - 100 / duration + 0.01f);
            Assert.Equal(50f, locomotive.DynamicBrakePercent);
            Assert.Equal(0.5f, locomotive.DynamicBrakeController.CurrentValue);
        }

        [Theory]
        [InlineData(ControllerPosition.Neutral)]
        [InlineData(ControllerPosition.DynamicBrakeHold)]
        public void NeutralWithoutCruiseControlReachesZeroAfterSixSeconds(ControllerPosition position)
        {
            var (controller, locomotive) = CreateController(position, 50);
            locomotive.ThrottleController.SetPercent(100);
            locomotive.LocalThrottlePercent = 100;
            for (int frame = 0; frame < 721; frame++)
            {
                controller.Update(1f / 120);
                locomotive.LocalThrottlePercent = locomotive.ThrottleController.SavedValue * 100;
                Assert.InRange(locomotive.ThrottlePercent, 0, 100);
                if (frame == 119)
                    Assert.InRange(locomotive.ThrottlePercent, 83.32f, 83.35f);
            }
            Assert.Equal(0f, locomotive.ThrottlePercent);
            Assert.Equal(50f, locomotive.DynamicBrakePercent);
        }

        [Theory]
        [InlineData(30)]
        [InlineData(60)]
        [InlineData(120)]
        public void AutomaticSouhlasRaisesForceLimitFromZero(int updatesPerSecond)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.ThrottleIncrease, -1, true);
            locomotive.CruiseControl.UseThrottleAsForceSelector = true;
            Assert.Equal(0f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            for (int frame = 0; frame < updatesPerSecond; frame++)
                controller.Update(1f / updatesPerSecond);
            Assert.InRange(locomotive.CruiseControl.SelectedMaxAccelerationPercent, 14.99f, 15.01f);
            Assert.Equal(CruiseControl.SpeedSelectorMode.Start, locomotive.CruiseControl.SpeedSelMode);
            Assert.Equal(0f, locomotive.ThrottleController.CurrentValue);
        }

        [Theory]
        [InlineData(ControllerPosition.Drive, CruiseControl.SpeedSelectorMode.On, 40f)]
        [InlineData(ControllerPosition.Neutral, CruiseControl.SpeedSelectorMode.Neutral, 40f)]
        [InlineData(ControllerPosition.Neutral, CruiseControl.SpeedSelectorMode.Neutral, 0f)]
        public void AutomaticDriveAndCoastSelectModeWithoutRaisingForce(
            ControllerPosition position, CruiseControl.SpeedSelectorMode expectedMode, float forcePercent)
        {
            var (controller, locomotive) = CreateController(position, -1, true);
            locomotive.CruiseControl.UseThrottleAsForceSelector = true;
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = forcePercent;
            controller.Update(1f / 60);
            float expectedForce = position == ControllerPosition.Neutral ? Math.Max(0, forcePercent - 100f / 6 / 60) : forcePercent;
            Assert.InRange(locomotive.CruiseControl.SelectedMaxAccelerationPercent, expectedForce - 0.001f, expectedForce + 0.001f);
            Assert.Equal(expectedMode, locomotive.CruiseControl.SpeedSelMode);
            Assert.Equal(0f, locomotive.ThrottleController.CurrentValue);
        }

        [Theory]
        [InlineData(99.9f)]
        [InlineData(100f)]
        public void AutomaticSouhlasRespectsMaximumForce(float forcePercent)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.ThrottleIncrease, -1, true);
            locomotive.CruiseControl.UseThrottleAsForceSelector = true;
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = forcePercent;
            controller.Update(1f / 30);
            Assert.Equal(100f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
        }

        [Theory]
        [InlineData(30)]
        [InlineData(120)]
        public void AutomaticNeutralLowersForceAndHoldsManualBrakeDespiteBrakePriority(int updatesPerSecond)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.Neutral, 100, true, 6);
            locomotive.CruiseControl.UseThrottleAsForceSelector = true;
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 100;
            locomotive.CruiseControl.DynamicBrakePriority = true;
            for (int frame = 0; frame < updatesPerSecond; frame++) controller.Update(1f / updatesPerSecond);
            Assert.InRange(locomotive.CruiseControl.SelectedMaxAccelerationPercent, 83.32f, 83.35f);
            Assert.Equal(1f, locomotive.DynamicBrakeController.CurrentValue);
            Assert.Equal(CruiseControl.SpeedSelectorMode.Neutral, locomotive.CruiseControl.SpeedSelMode);
        }

        [Theory]
        [InlineData(ControllerPosition.Drive)]
        [InlineData(ControllerPosition.ThrottleIncrease)]
        public void AutomaticDrivingReleasesBrakeBeforePermittingTraction(ControllerPosition position)
        {
            var (controller, locomotive) = CreateController(position, 50, true);
            locomotive.CruiseControl.UseThrottleAsForceSelector = true;
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 40;
            locomotive.CruiseControl.DynamicBrakePriority = true;
            for (int frame = 0; frame < 60; frame++) controller.Update(1f / 60);
            Assert.InRange(locomotive.DynamicBrakeController.CurrentValue, 0.2499f, 0.2501f);
            Assert.Equal(40f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            Assert.Equal(CruiseControl.SpeedSelectorMode.Neutral, locomotive.CruiseControl.SpeedSelMode);
            for (int frame = 0; frame < 141; frame++) controller.Update(1f / 60);
            Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
            Assert.False(locomotive.CruiseControl.DynamicBrakePriority);
            Assert.Equal(position == ControllerPosition.Drive ? CruiseControl.SpeedSelectorMode.On : CruiseControl.SpeedSelectorMode.Start,
                locomotive.CruiseControl.SpeedSelMode);
        }

        [Theory]
        [InlineData(30)]
        [InlineData(120)]
        public void AutomaticBrakeWaitsForZeroForceLimitAndIncreasesOverTime(int updatesPerSecond)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.DynamicBrakeIncrease, -1, true);
            locomotive.CruiseControl.UseThrottleAsForceSelector = true;
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 100;
            for (int frame = 0; frame < updatesPerSecond; frame++)
            {
                controller.Update(1f / updatesPerSecond);
                locomotive.LocalDynamicBrakePercent = locomotive.DynamicBrakeController.SavedValue * 100;
            }
            Assert.Equal(100f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
            Assert.False(locomotive.CruiseControl.DynamicBrakePriority);
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 0;
            for (int frame = 0; frame < updatesPerSecond; frame++)
            {
                controller.Update(1f / updatesPerSecond);
                locomotive.LocalDynamicBrakePercent = locomotive.DynamicBrakeController.SavedValue * 100;
            }
            Assert.InRange(locomotive.DynamicBrakeController.CurrentValue, 0.2499f, 0.2501f);
            Assert.True(locomotive.CruiseControl.DynamicBrakePriority);
        }

        [Theory]
        [InlineData(0f, false)]
        [InlineData(100f, true)]
        public void RegulatorCanStartFromStandstillOnlyWithNonzeroStartupPowerCap(float startupPowerCap, bool shouldApplyPower)
        {
            var (controller, locomotive) = CreateController(ControllerPosition.ThrottleIncrease, -1, true);
            locomotive.Train.Cars = new List<TrainCar> { locomotive };
            locomotive.MaxForceN = 70000;
            locomotive.MaxCurrentA = 1400;
            locomotive.BrakeSystem = Uninitialized<AirSinglePipe>();
            locomotive.BrakeSystem.BrakeLine1PressurePSI = 90;
            locomotive.TrainBrakeController = new ScriptedBrakeController(locomotive) { MaxPressurePSI = 90 };
            locomotive.CruiseControl = new CruiseControl(locomotive)
            {
                SpeedRegMode = CruiseControl.SpeedRegulatorMode.Auto,
                SpeedRegulatorMaxForcePercentUnits = true,
                UseThrottleAsForceSelector = true,
                SelectedSpeedMpS = 10,
                PowerReductionValue = startupPowerCap,
            };
            locomotive.CruiseControl.SpeedRegulatorOptions.Add("startfromzero");
            typeof(CruiseControl).GetField("reducingForce", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(locomotive.CruiseControl, true);
            controller.Update(1);
            locomotive.CruiseControl.CalculateRequiredForce(0.5f, 0);
            var output = locomotive.CruiseControl.CCThrottleOrDynBrakePercent;
            if (shouldApplyPower) Assert.InRange(output, 0.01f, 15f);
            else Assert.Equal(0f, output);
        }

        [Theory]
        [InlineData(ControllerPosition.ThrottleIncrease, true)]
        [InlineData(ControllerPosition.Drive, true)]
        [InlineData(ControllerPosition.Neutral, false)]
        public void SeparateSpeedSelectorNeutralPreservesTractionCommand(ControllerPosition position, bool shouldApplyPower)
        {
            var (controller, locomotive) = CreateController(position, -1, true);
            locomotive.Train.Cars = new List<TrainCar> { locomotive };
            locomotive.MaxForceN = 70000;
            locomotive.MaxCurrentA = 1400;
            locomotive.BrakeSystem = Uninitialized<AirSinglePipe>();
            locomotive.BrakeSystem.BrakeLine1PressurePSI = 90;
            locomotive.TrainBrakeController = new ScriptedBrakeController(locomotive) { MaxPressurePSI = 90 };
            locomotive.CruiseControl = new CruiseControl(locomotive)
            {
                SpeedRegMode = CruiseControl.SpeedRegulatorMode.Auto,
                SpeedRegulatorMaxForcePercentUnits = true,
                UseThrottleAsForceSelector = true,
                SelectedMaxAccelerationPercent = 40,
                SelectedSpeedMpS = 10,
                PowerReductionValue = 100,
            };
            locomotive.CruiseControl.SpeedRegulatorOptions.Add("startfromzero");
            var speedSelector = new MultiPositionController(locomotive) { controllerBinding = ControllerBinding.SelectedSpeed };
            speedSelector.PositionsList.Add(new MultiPositionController.Position("Neutral", "Default", ""));
            speedSelector.Initialize();

            // Follow the locomotive's MPC update order: driving handle, then speed selector.
            for (int frame = 0; frame < 120; frame++)
            {
                controller.Update(1f / 60);
                var expectedMode = locomotive.CruiseControl.SpeedSelMode;
                var expectedForceLimit = locomotive.CruiseControl.SelectedMaxAccelerationPercent;
                speedSelector.Update(1f / 60);
                Assert.Equal(expectedMode, locomotive.CruiseControl.SpeedSelMode);
                Assert.Equal(expectedForceLimit, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
                Assert.Equal(10f, locomotive.CruiseControl.SelectedSpeedMpS);
                locomotive.CruiseControl.CalculateRequiredForce(1f / 60, 0);
            }
            if (shouldApplyPower) Assert.True(locomotive.CruiseControl.CCThrottleOrDynBrakePercent > 0);
            else Assert.Equal(0f, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
        }

        static (MultiPositionController controller, MSTSLocomotive locomotive) CreateRunningRegulator()
        {
            var (controller, locomotive) = CreateController(ControllerPosition.Neutral, -1, true);
            locomotive.Train.Cars = new List<TrainCar> { locomotive };
            locomotive.Train.LeadLocomotiveIndex = 0;
            locomotive.MultiPositionControllers = new List<MultiPositionController> { controller };
            locomotive.MaxForceN = 70000;
            locomotive.MaxCurrentA = 1400;
            locomotive.BrakeSystem = Uninitialized<AirSinglePipe>();
            locomotive.BrakeSystem.BrakeLine1PressurePSI = 90;
            locomotive.TrainBrakeController = new ScriptedBrakeController(locomotive) { MaxPressurePSI = 90 };
            locomotive.TrainBrakeController.Notches.Add(new MSTSNotch(0, false, (int)ORTS.Scripting.Api.ControllerState.Release));
            typeof(ScriptedBrakeController).GetField("Script", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(locomotive.TrainBrakeController, new MSTSBrakeController());
            locomotive.CruiseControl = new CruiseControl(locomotive)
            {
                SpeedRegMode = CruiseControl.SpeedRegulatorMode.Auto,
                SpeedRegulatorMaxForcePercentUnits = true,
                UseThrottleAsForceSelector = true,
                SelectedMaxAccelerationPercent = 80,
                SelectedSpeedMpS = 10,
                ThrottleFullRangeDecreaseTimeSeconds = 6,
                CCThrottleOrDynBrakePercent = 60,
                PowerReductionValue = 100,
            };
            locomotive.LocalThrottlePercent = 60;
            return (controller, locomotive);
        }

        static void SelectPosition(MultiPositionController controller, ControllerPosition position)
        {
            controller.PositionsList[0] = new MultiPositionController.Position(position.ToString(), "Default", "");
            controller.Initialize();
            controller.controllerPosition = position;
        }

        static void UpdateRegulatorAndMPC(MultiPositionController controller, MSTSLocomotive locomotive, float elapsedSeconds)
        {
            // Publish the preceding regulator output, then update CC and MPC in locomotive order.
            locomotive.LocalThrottlePercent = locomotive.CruiseControl.ThrottlePercent ?? locomotive.LocalThrottlePercent;
            float manualBrake = locomotive.DynamicBrakeController.SavedValue > 0
                ? locomotive.DynamicBrakeController.SavedValue * 100 : -1;
            locomotive.LocalDynamicBrakePercent = Math.Max(manualBrake, locomotive.CruiseControl.DynamicBrakePercent ?? -1);
            locomotive.CruiseControl.Update(elapsedSeconds);
            controller.Update(elapsedSeconds);
        }

        [Theory]
        [InlineData(30, false)]
        [InlineData(120, false)]
        [InlineData(30, true)]
        [InlineData(120, true)]
        public void AutomaticVLowersTractionOnlyWhenTheSelectedLimitRequiresIt(int updatesPerSecond, bool usePhysicalRamps)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            var cruiseControl = locomotive.CruiseControl;
            locomotive.EventHandlers = new();
            locomotive.SpeedMpS = locomotive.AbsSpeedMpS = locomotive.WheelSpeedMpS = locomotive.AbsWheelSpeedMpS =
                locomotive.AbsTractionSpeedMpS = 10;
            if (usePhysicalRamps)
            {
                locomotive.Train.MassKg = 220000;
                locomotive.MaxSpeedMpS = 45;
                locomotive.MaxPowerW = 5000000;
                locomotive.LocomotivePowerSupply.MainPowerSupplyState = ORTS.Scripting.Api.PowerSupplyState.PowerOn;
                locomotive.TractionForceN = locomotive.MaxForceN * 0.6f;
                typeof(MSTSLocomotive).GetField("TractionForceRampDownNpS", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(locomotive, 14000f);
                typeof(MSTSLocomotive).GetField("TractionForceRampDownToZeroNpS", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(locomotive, 25000f);
            }
            float step = 1f / updatesPerSecond;
            controller.PositionsList.Insert(0, new MultiPositionController.Position("Drive", "Stable", ""));
            controller.DoMovement(MultiPositionController.Movement.Forward);
            controller.Update(0);
            UpdateRegulatorAndMPC(controller, locomotive, step);
            controller.DoMovement(MultiPositionController.Movement.Aft);
            controller.Update(0);

            for (int frame = 0; frame < updatesPerSecond; frame++)
            {
                UpdateRegulatorAndMPC(controller, locomotive, step);
                Assert.InRange(cruiseControl.ThrottlePercent.Value, 59.99f, 60.01f);
            }
            Assert.InRange(cruiseControl.SelectedMaxAccelerationPercent, 63.32f, 63.35f);

            for (int frame = 0; frame < 2 * updatesPerSecond; frame++)
            {
                float previousThrottle = cruiseControl.ThrottlePercent.Value;
                UpdateRegulatorAndMPC(controller, locomotive, step);
                Assert.InRange(cruiseControl.ThrottlePercent.Value, 29.99f, previousThrottle + 0.001f);
            }
            float reducedThrottle = cruiseControl.ThrottlePercent.Value;
            Assert.InRange(reducedThrottle, 29.99f, 30.6f);

            controller.DoMovement(MultiPositionController.Movement.Forward);
            for (int frame = 0; frame < updatesPerSecond; frame++)
            {
                UpdateRegulatorAndMPC(controller, locomotive, step);
                Assert.InRange(cruiseControl.ThrottlePercent.Value, 29.99f, reducedThrottle + 0.001f);
            }

            if (usePhysicalRamps)
                typeof(MSTSLocomotive).GetField("TractionForceRampDownNpS", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(locomotive, 3500f);
            controller.DoMovement(MultiPositionController.Movement.Aft);
            bool releasedResidualTraction = false;
            float maximumReleasePerSampleN = 25000f * (cruiseControl.SamplingPeriodS + step);
            for (int frame = 0; frame < 3 * updatesPerSecond; frame++)
            {
                float previousThrottle = cruiseControl.ThrottlePercent.Value;
                UpdateRegulatorAndMPC(controller, locomotive, step);
                Assert.InRange(cruiseControl.ThrottlePercent.Value, 0, previousThrottle + 0.001f);
                if (usePhysicalRamps && cruiseControl.SelectedMaxAccelerationPercent == 0 && previousThrottle > 1)
                {
                    float previousForceN = locomotive.GetAvailableTractionForceN(previousThrottle / 100);
                    float forceN = locomotive.GetAvailableTractionForceN(cruiseControl.ThrottlePercent.Value / 100);
                    Assert.InRange(previousForceN - forceN, 0, maximumReleasePerSampleN + 1);
                    releasedResidualTraction = true;
                }
            }
            Assert.Equal(usePhysicalRamps, releasedResidualTraction);
            Assert.Equal(0f, cruiseControl.SelectedMaxAccelerationPercent);
            Assert.Equal(0f, cruiseControl.ThrottlePercent);
        }

        [Theory]
        [InlineData(ControllerPosition.DynamicBrakeIncrease, 30)]
        [InlineData(ControllerPosition.DynamicBrakeIncrease, 120)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast, 30)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast, 120)]
        public void AutomaticBEHoldsResidualTractionUntilItIsReducedInNeutral(ControllerPosition brakePosition, int updatesPerSecond)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            float elapsedSeconds = 1f / updatesPerSecond;
            for (int frame = 0; frame < 2 * updatesPerSecond; frame++)
                UpdateRegulatorAndMPC(controller, locomotive, elapsedSeconds);
            Assert.InRange(locomotive.CruiseControl.CCThrottleOrDynBrakePercent, 46.65f, 47.25f);
            float remainingThrottle = locomotive.CruiseControl.CCThrottleOrDynBrakePercent;
            float remainingForceLimit = locomotive.CruiseControl.SelectedMaxAccelerationPercent;

            SelectPosition(controller, brakePosition);
            for (int frame = 0; frame < updatesPerSecond * 2; frame++)
            {
                UpdateRegulatorAndMPC(controller, locomotive, elapsedSeconds);
                Assert.Equal(remainingThrottle, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
                Assert.Equal(remainingForceLimit, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
                Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
                Assert.False(locomotive.CruiseControl.DynamicBrakePriority);
            }

            SelectPosition(controller, ControllerPosition.Neutral);
            for (int frame = 0; frame < updatesPerSecond * 4; frame++)
                UpdateRegulatorAndMPC(controller, locomotive, elapsedSeconds);
            Assert.Equal(0f, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
            Assert.Equal(0f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            SelectPosition(controller, brakePosition);
            for (int frame = 0; frame < 3; frame++)
                UpdateRegulatorAndMPC(controller, locomotive, elapsedSeconds);
            Assert.True(locomotive.DynamicBrakeController.CurrentValue > 0);
            Assert.Equal(0f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            Assert.True(locomotive.CruiseControl.DynamicBrakePriority);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AutomaticBEStillAllowsBrakePipeAndTCSToCutTraction(bool tcsEmergency)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            SelectPosition(controller, ControllerPosition.DynamicBrakeIncrease);
            if (tcsEmergency)
                typeof(ScriptedBrakeController).GetField("tcsEmergencyBraking", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(locomotive.TrainBrakeController, true);
            else locomotive.BrakeSystem.BrakeLine1PressurePSI = 80;
            UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            Assert.Equal(0f, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
        }

        [Fact]
        public void AutomaticBEHoldDoesNotApplyToOtherCruiseControllers()
        {
            var (controller, locomotive) = CreateRunningRegulator();
            locomotive.CruiseControl.UseThrottleAsForceSelector = false;
            SelectPosition(controller, ControllerPosition.DynamicBrakeIncrease);
            UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            Assert.InRange(locomotive.CruiseControl.CCThrottleOrDynBrakePercent, 59.4f, 59.5f);
        }

        [Theory]
        [InlineData(ControllerPosition.DynamicBrakeIncrease)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast)]
        public void AutomaticBEWaitsForSelectedForceEvenWhenThrottleIsZero(ControllerPosition brakePosition)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 50;
            locomotive.CruiseControl.CCThrottleOrDynBrakePercent = 0;
            locomotive.LocalThrottlePercent = 0;
            for (int frame = 0; frame < 60; frame++) UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            float forceLimit = locomotive.CruiseControl.SelectedMaxAccelerationPercent;
            Assert.InRange(forceLimit, 33.32f, 33.35f);
            SelectPosition(controller, brakePosition);
            for (int frame = 0; frame < 60; frame++)
            {
                UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
                Assert.Equal(forceLimit, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
                Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
            }
            SelectPosition(controller, ControllerPosition.Neutral);
            for (int frame = 0; frame < 121; frame++) UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            Assert.Equal(0f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            SelectPosition(controller, brakePosition);
            UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            Assert.True(locomotive.DynamicBrakeController.CurrentValue > 0);
        }

        [Theory]
        [InlineData(ControllerPosition.DynamicBrakeIncrease)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast)]
        public void AutomaticVLimitsRegulatorBrakeAndBEHoldsItUntilSelectedForceIsZero(ControllerPosition brakePosition)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 50;
            locomotive.CruiseControl.CCThrottleOrDynBrakePercent = -9;
            locomotive.CruiseControl.DynamicBrakeFullRangeDecreaseTimeSeconds = 6;
            locomotive.CruiseControl.DynamicBrakeIsSelectedForceDependant = true;
            locomotive.DynamicBrakeAvailable = true;
            locomotive.LocalThrottlePercent = 0;
            locomotive.LocalDynamicBrakePercent = 9;
            locomotive.WheelSpeedMpS = 20;
            locomotive.AbsWheelSpeedMpS = 20;
            locomotive.SpeedMpS = 20;
            // Downhill braking remains available while V lowers a force limit above the demand.
            controller.Update(1f / 60);
            for (int frame = 0; frame < 60; frame++) UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            Assert.Equal(-9f, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
            Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
            float brakeDemand = locomotive.CruiseControl.CCThrottleOrDynBrakePercent;
            float forceLimit = locomotive.CruiseControl.SelectedMaxAccelerationPercent;
            SelectPosition(controller, brakePosition);
            for (int frame = 0; frame < 60; frame++)
            {
                UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
                Assert.Equal(forceLimit, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
                Assert.Equal(brakeDemand, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
                Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
            }
            SelectPosition(controller, ControllerPosition.Neutral);
            bool releasedAfterForceReachedZero = false;
            for (int frame = 0; frame < 240; frame++)
            {
                float previousBrakeDemand = locomotive.CruiseControl.CCThrottleOrDynBrakePercent;
                UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
                if (locomotive.CruiseControl.SelectedMaxAccelerationPercent == 0 && previousBrakeDemand < 0)
                {
                    Assert.InRange(locomotive.CruiseControl.CCThrottleOrDynBrakePercent - previousBrakeDemand, 0, 100f / 6 / 30 + 0.001f);
                    releasedAfterForceReachedZero = true;
                }
            }
            Assert.Equal(0f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            Assert.True(releasedAfterForceReachedZero);
            Assert.Equal(0f, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
            Assert.Equal(0f, locomotive.DynamicBrakeController.CurrentValue);
            Assert.False(locomotive.CruiseControl.DynamicBrakePriority);
            SelectPosition(controller, brakePosition);
            UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            Assert.True(locomotive.DynamicBrakeController.CurrentValue > 0);
        }

        [Theory]
        [InlineData(30, true)]
        [InlineData(120, true)]
        [InlineData(60, false)]
        public void AutomaticVPreservesDownhillRegulationWithoutApplyingTraction(int updatesPerSecond, bool overspeed)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 50;
            locomotive.CruiseControl.CCThrottleOrDynBrakePercent = -9;
            locomotive.CruiseControl.DynamicBrakeFullRangeIncreaseTimeSeconds = 6;
            locomotive.CruiseControl.DynamicBrakeFullRangeDecreaseTimeSeconds = 6;
            locomotive.CruiseControl.DynamicBrakeIsSelectedForceDependant = true;
            locomotive.CruiseControl.StartReducingSpeedDeltaDownwards = 1;
            locomotive.DynamicBrakeAvailable = true;
            locomotive.LocalThrottlePercent = 0;
            locomotive.LocalDynamicBrakePercent = 9;
            locomotive.WheelSpeedMpS = overspeed ? 11 : 9;
            locomotive.AbsWheelSpeedMpS = locomotive.WheelSpeedMpS;
            locomotive.SpeedMpS = locomotive.WheelSpeedMpS;
            controller.Update(0);

            bool limitedBrake = false;
            // CC samples separately from MPC updates, so its cap can lag by one sampling interval.
            float samplingTolerance = 100f / 6 * (locomotive.CruiseControl.SamplingPeriodS + 1f / updatesPerSecond) + 0.001f;
            for (int frame = 0; frame < updatesPerSecond * 4; frame++)
            {
                float previousLimit = locomotive.CruiseControl.SelectedMaxAccelerationPercent;
                UpdateRegulatorAndMPC(controller, locomotive, 1f / updatesPerSecond);
                Assert.Equal(0f, locomotive.CruiseControl.ThrottlePercent);
                Assert.InRange(locomotive.CruiseControl.CCThrottleOrDynBrakePercent, -previousLimit - samplingTolerance, 0);
                if (overspeed && previousLimit > 20)
                    Assert.True(locomotive.CruiseControl.DynamicBrakePercent >= 9);
                if (overspeed && previousLimit > 0 && previousLimit < 9)
                {
                    Assert.InRange(locomotive.CruiseControl.DynamicBrakePercent.Value, previousLimit - 0.001f, previousLimit + samplingTolerance);
                    limitedBrake = true;
                }
            }
            Assert.Equal(0f, locomotive.CruiseControl.SelectedMaxAccelerationPercent);
            Assert.Equal(0f, locomotive.CruiseControl.CCThrottleOrDynBrakePercent);
            Assert.Equal(overspeed, limitedBrake);
        }

        [Theory]
        [InlineData(ControllerPosition.DynamicBrakeIncrease)]
        [InlineData(ControllerPosition.DynamicBrakeIncreaseFast)]
        public void AutomaticVStillHoldsBrakeAppliedManuallyWithBE(ControllerPosition brakePosition)
        {
            var (controller, locomotive) = CreateRunningRegulator();
            locomotive.CruiseControl.SelectedMaxAccelerationPercent = 0;
            locomotive.CruiseControl.CCThrottleOrDynBrakePercent = 0;
            locomotive.LocalThrottlePercent = 0;
            SelectPosition(controller, brakePosition);
            for (int frame = 0; frame < 60; frame++) UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
            float manualBrakeDemand = locomotive.DynamicBrakeController.CurrentValue;
            Assert.True(manualBrakeDemand > 0);
            SelectPosition(controller, ControllerPosition.Neutral);
            for (int frame = 0; frame < 300; frame++)
            {
                UpdateRegulatorAndMPC(controller, locomotive, 1f / 60);
                Assert.Equal(manualBrakeDemand, locomotive.DynamicBrakeController.CurrentValue);
                Assert.True(locomotive.CruiseControl.DynamicBrakePriority);
            }
        }
    }
}
