using UnityEngine;

namespace Y4NGZCompany.Contracts.Payload
{
    public partial class PayloadCartController
    {
        // The swept dock that seats a pulled cart's MagnetPoint on a ship magnet, server-only and
        // counted in motor time. It moves through SweepMotion and turns in the clear 2-degree poses
        // ResolveMotionRotation takes, so it stops at everything the motor stops at, the magnet's own
        // colliders included: the docked motion box stands about 8 cm clear of the magnet's face,
        // outside the sweep skin.
        //
        // The magnet takes the cart by its plate. The plate travels in a straight line, inside the dock
        // radius, to a stand-off point MagnetDockStandoff outward of the dock, and the cart turns about
        // the plate on the way, so its box swings up and out beneath the plate and away from the magnet.
        // Once turned, the plate moves onto the dock, and the cart hangs plate-first on the magnet with
        // its box reaching 1.37 m outward.
        private enum MagnetDockStep { Moving, Docked, Stalled }
        private const float MagnetDockStandoff = .6f;
        // A dock that gains neither MagnetDockProgressMetres of path nor MagnetDockProgressDegrees of
        // turn on its best for MagnetDockStallSeconds has stalled.
        private const float MagnetDockStallSeconds = 1.5f;
        private const float MagnetDockProgressMetres = .01f, MagnetDockProgressDegrees = .5f;
        // Within these of the dock the plate is set on it exactly.
        private const float MagnetDockArriveMetres = .01f, MagnetDockArriveDegrees = .5f;
        private Vector3 _magnetDockPlate;
        private Vector3 _magnetDockStandoffPoint;
        private Quaternion _magnetDockRotation;
        // From the plate to the root, in the cart's frame.
        private Vector3 _magnetDockArm;
        private float _magnetDockSpeed;
        private float _magnetDockStalledFor;
        private float _magnetDockBestRemaining;
        private float _magnetDockBestAngle;

        /// <summary>
        /// Starts a dock, from rest, that puts the cart's MagnetPoint on <paramref name="dock"/>,
        /// whose forward faces the magnet.
        /// </summary>
        private void BeginMagnetDock(Pose dock)
        {
            _magnetDockArm = Quaternion.Inverse(transform.rotation) * (transform.position - MagnetPoint.position);
            _magnetDockRotation = dock.rotation * Quaternion.Inverse(Quaternion.Inverse(transform.rotation) * MagnetPoint.rotation);
            _magnetDockPlate = dock.position;
            _magnetDockStandoffPoint = dock.position - dock.rotation * Vector3.forward * MagnetDockStandoff;
            _magnetDockSpeed = 0f;
            _magnetDockStalledFor = 0f;
            _magnetDockBestRemaining = _magnetDockBestAngle = float.PositiveInfinity;
        }

        /// <summary>
        /// One dock step. The cart turns about its plate toward the dock rotation by at most
        /// <see cref="PayloadCartMotionMath.MagnetDockTurnRate"/> * dt, as far as the turn is clear, and
        /// the plate moves toward the stand-off point, or the dock once turned, at
        /// <see cref="PayloadCartMotionMath.EasedSpeed"/> over the path left, through the sweep. Docked
        /// within <see cref="MagnetDockArriveMetres"/> and <see cref="MagnetDockArriveDegrees"/> of the
        /// dock, which the cart is then set on; Stalled after <see cref="MagnetDockStallSeconds"/>
        /// without progress.
        /// </summary>
        private MagnetDockStep StepMagnetDock(float dt)
        {
            Vector3 position = transform.position;
            Quaternion rotation = ResolveDockTurn(ref position, transform.rotation, Quaternion.RotateTowards(
                transform.rotation, _magnetDockRotation, PayloadCartMotionMath.MagnetDockTurnRate * dt));
            float angle = Quaternion.Angle(rotation, _magnetDockRotation);
            bool turned = angle <= MagnetDockArriveDegrees;
            Vector3 aim = turned ? _magnetDockPlate : _magnetDockStandoffPoint;
            float after = turned ? 0f : MagnetDockStandoff;
            Vector3 plate = position - rotation * _magnetDockArm;
            float distance = Vector3.Distance(plate, aim);
            Vector3 resolved = position;
            if (distance > 0f)
            {
                _magnetDockSpeed = PayloadCartMotionMath.EasedSpeed(_magnetDockSpeed, distance + after, PayloadCartMotionMath.MagnetDockSpeed,
                    PayloadCartMotionMath.MagnetDockAcceleration, PayloadCartMotionMath.MagnetDockArrivalSpeed, dt);
                Vector3 movement = (aim - plate) * (Mathf.Min(_magnetDockSpeed * dt, distance) / distance);
                resolved = SweepMotion(position, movement, rotation);
                // A dock the sweep held back carries on from the speed it made, so it eases in again.
                if ((resolved - (position + movement)).sqrMagnitude > 1e-8f)
                    _magnetDockSpeed = Vector3.Distance(resolved, position) / Mathf.Max(.001f, dt);
            }
            else _magnetDockSpeed = 0f;
            transform.SetPositionAndRotation(resolved, rotation);
            plate = resolved - rotation * _magnetDockArm;
            if (turned && Vector3.Distance(plate, _magnetDockPlate) <= MagnetDockArriveMetres)
            {
                transform.SetPositionAndRotation(_magnetDockPlate + _magnetDockRotation * _magnetDockArm, _magnetDockRotation);
                return MagnetDockStep.Docked;
            }
            float remaining = Vector3.Distance(plate, aim) + after;
            if (remaining < _magnetDockBestRemaining - MagnetDockProgressMetres || angle < _magnetDockBestAngle - MagnetDockProgressDegrees)
            {
                _magnetDockBestRemaining = Mathf.Min(_magnetDockBestRemaining, remaining);
                _magnetDockBestAngle = Mathf.Min(_magnetDockBestAngle, angle);
                _magnetDockStalledFor = 0f;
            }
            else _magnetDockStalledFor += dt;
            return _magnetDockStalledFor >= MagnetDockStallSeconds ? MagnetDockStep.Stalled : MagnetDockStep.Moving;
        }

        /// <summary>
        /// <see cref="ResolveMotionRotation"/> about the plate instead of the root: the furthest clear
        /// 2-degree pose toward <paramref name="to"/>, with the root carried round the plate into
        /// <paramref name="position"/>.
        /// </summary>
        private Quaternion ResolveDockTurn(ref Vector3 position, Quaternion from, Quaternion to)
        {
            Vector3 plate = position - from * _magnetDockArm;
            int steps = Mathf.Max(1, Mathf.CeilToInt(Quaternion.Angle(from, to) / 2f));
            Quaternion accepted = from;
            for (int i = 1; i <= steps; i++)
            {
                Quaternion candidate = Quaternion.Slerp(from, to, i / (float)steps);
                Vector3 root = plate + candidate * _magnetDockArm;
                if (!MotionPoseClear(root, candidate)) break;
                accepted = candidate;
                position = root;
            }
            return accepted;
        }
    }
}
