using System;
using System.Collections.Generic;
using System.IO;

namespace Igtap.Tas.Core.Simulation
{
    // A reconstructed prefix supplies a search anchor, not a replacement movie.
    // Check transient composite contacts and floating-origin render rounding
    // without copying witness values into the simulation or relaxing the anchor.
    public sealed class NativePrefixValidator
    {
        private readonly IReadOnlyList<SimulationSample> _expected;
        private readonly bool _customMap;
        private int _observed, _contactPus;
        private SimulationSample _previousActual, _fromActual, _fromExpected;
        private bool _renderMustRecover;
        public int PhysicsResiduals { get; private set; }
        public int RenderRoundingSamples { get; private set; }
        public int RecoveredContactSamples { get; private set; }
        public int AdditionalVelocityResiduals { get; private set; }
        public const double ContactVelocityResidual = .001;

        public NativePrefixValidator(IReadOnlyList<SimulationSample> expected, bool customMap)
        { _expected=expected ?? throw new ArgumentNullException(nameof(expected)); _customMap=customMap; }

        public void Match(SimulationSample actual, float gravityStep, bool solidContact,
            MotionVector renderParent = default, float interpolation = float.NaN)
        {
            if(_observed>=_expected.Count) throw new InvalidDataException("Native prefix witness is incomplete.");
            var expected=_expected[_observed];
            if(actual.Frame!=expected.Frame || actual.Pu!=expected.Pu || actual.Phase!=expected.Phase || actual.Fields.Count!=expected.Fields.Count)
                Fail(actual,"sample schedule");
            bool intermediate=_customMap && _observed>0 && _observed<_expected.Count-1;
            // A frame with two PUs lacks the intermediate body pose. Wait for
            // the next fully witnessed step before attempting a reconstruction.
            if (_customMap && actual.Pu != 0)
            {
                _fromActual = actual.Pu == 1 ? _previousActual : null;
                _fromExpected = _fromActual == null ? null : _expected[_observed - 1];
            }
            bool renderRounded = false;
            bool contactMismatch=false;
            int residuals=0, extraVelocity=0;
            foreach(var pair in expected.Fields)
            {
                if(!actual.Fields.TryGetValue(pair.Key,out string value)) Fail(actual,pair.Key);
                if(pair.Value==value) continue;
                if(CustomMapPhysics.Matches(pair.Key,pair.Value,value,_customMap)) { residuals++; continue; }
                if (intermediate && !_renderMustRecover && actual.Phase == "frame-end" &&
                    (pair.Key == "render/position/x" || pair.Key == "render/position/y") &&
                    RenderRounding(expected, actual, pair.Key, renderParent, interpolation))
                { renderRounded = true; continue; }
                if(intermediate && solidContact && pair.Key=="movement/Velocity/y" &&
                    expected.Fields.TryGetValue("movement/recentlyJumped",out var recent) && recent=="False" &&
                    expected.Fields.TryGetValue("movement/momentum/y",out var momentum) && Read(momentum,out var m) && m==0 &&
                    ContactClear(pair.Value,value,gravityStep))
                { contactMismatch=true; continue; }
                // Keep the established position bound. Only the almost-zero
                // contact-solver remainder in vertical body velocity gets its
                // own bound, and the final sample uses the usual strict policy.
                if(intermediate && solidContact && pair.Key=="body/velocity/y" &&
                    ContactRemainder(pair.Value,value,gravityStep))
                { residuals++; extraVelocity++; continue; }
                Fail(actual,pair.Key);
            }
            if (renderRounded && (contactMismatch || extraVelocity != 0)) Fail(actual,"render rounding during a contact mismatch");
            _renderMustRecover = renderRounded;
            if (renderRounded) RenderRoundingSamples++;
            if (_customMap) _previousActual = actual;
            if(contactMismatch)
            {
                _contactPus+=actual.Pu;
                if(_contactPus>1 || _contactPus==0) Fail(actual,"movement/Velocity/y; contact difference did not clear by the next PU");
                RecoveredContactSamples++;
            }
            else _contactPus=0;
            PhysicsResiduals+=residuals;
            AdditionalVelocityResiduals+=extraVelocity;
            _observed++;
        }

        public void Complete()
        { if(_observed!=_expected.Count || _observed==0) throw new InvalidDataException("Unconsumed native prefix samples."); }

        // Unity stores the player's position relative to its parent. On maps
        // far from zero two nearly identical blends can round to adjacent local
        // floats. Require both observed transforms to be reproduced bit for bit.
        private bool RenderRounding(SimulationSample expected, SimulationSample actual, string field,
            MotionVector parent, float alpha)
        {
            if (_fromActual == null || !(alpha >= 0 && alpha <= 1)) return false;
            bool x = field == "render/position/x";
            float offset = x ? parent.X : parent.Y;
            string origin = x ? "origin/x" : "origin/y";
            string position = x ? "body/position/x" : "body/position/y";
            if (offset == 0 || !Movie.Finite(offset) ||
                !expected.Fields.TryGetValue(origin, out var current) || !Read(current, out var shift) || shift != offset ||
                !_fromExpected.Fields.TryGetValue(origin, out var previous) || previous != current) return false;

            bool Reconstruct(SimulationSample from, SimulationSample to, out float blend, out float local)
            {
                blend = local = 0;
                if (!from.Fields.TryGetValue(position, out var start) || !Read(start, out var a) ||
                    !to.Fields.TryGetValue(position, out var end) || !Read(end, out var b)) return false;
                blend = NativeFrameClock.Blend(a, b, alpha);
                local = blend - offset;
                return Movie.Finite(local) && SimulationTraceComparer.Float(offset + local) == to.Fields[field];
            }

            return Reconstruct(_fromExpected, expected, out var native, out var localNative) &&
                Reconstruct(_fromActual, actual, out var model, out var localModel) &&
                Math.Abs((double)native - model) <= CustomMapPhysics.PrefixTolerance &&
                Math.Abs((long)BitConverter.SingleToInt32Bits(localNative) - BitConverter.SingleToInt32Bits(localModel)) == 1 &&
                Math.Abs((double)localNative - localModel) <= 1.0 / 256;
        }

        private static bool ContactClear(string expected,string actual,float step)
            => Movie.Finite(step) && step<0 && Read(expected,out var a) && Read(actual,out var b) &&
                (a==0 && b==step || b==0 && a==step);
        private static bool ContactRemainder(string expected,string actual,float step)
            => Movie.Finite(step) && Read(expected,out var a) && Read(actual,out var b) &&
                Math.Abs((double)a-b)<=ContactVelocityResidual &&
                (Math.Abs(a)<=ContactVelocityResidual && Math.Abs(b)<=ContactVelocityResidual ||
                 Math.Abs((double)a-step)<=ContactVelocityResidual && Math.Abs((double)b-step)<=ContactVelocityResidual);
        private static bool Read(string value,out float number)
        {
            number=0;
            if(value?.Length!=8 || !uint.TryParse(value,System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out var bits)) return false;
            number=BitConverter.Int32BitsToSingle(unchecked((int)bits)); return Movie.Finite(number);
        }
        private static void Fail(SimulationSample sample,string field)
            => throw new InvalidDataException("Native search prefix differs at frame " + sample.Frame + " (" + field + ").");
    }
}
