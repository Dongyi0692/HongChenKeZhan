using System.Collections.Generic;
using UnityEngine;

namespace FengChenInn
{
    [RequireComponent(typeof(CombatActor), typeof(CharacterController))]
    public sealed class EnemyCombatAI : MonoBehaviour
    {
        public enum Behaviour { Waiting, Approach, Windup, Strike, Recovery, Stagger, Defeated }
        public float moveSpeed = 2.1f, turnSpeed = 420f, engageDistance = 1.45f;
        public float attackInterval = .65f, detectionRadius = 30f;
        [Header("Readable group combat")]
        public bool coordinateGruntAttacks = true;
        [Min(0f)] public float sharedAttackGap = .28f;
        [Header("Respond to actual hits")]
        [Min(0f)] public float retaliationDuration = 2f;
        [Header("Close-contact breathing room")]
        [Min(0f)] public float closeContactBuffer = .16f;
        [Range(.1f, .6f)] public float giveSpaceDistance = .4f;
        [Range(.1f, .8f)] public float giveSpacePause = .35f;
        public CombatAttack[] attacks = System.Array.Empty<CombatAttack>();
        public bool CombatEnabled { get; private set; }
        public CombatActor Target { get; private set; }
        public Behaviour State { get; private set; }
        public CombatActor Actor { get; private set; }
        public bool GivingSpace => givingSpace || spacePauseUntil > Time.time;
        public bool SpacePathBlocked { get; private set; }
        CharacterController motor;
        float cooldown, verticalVelocity, retargetClock;
        bool groundedFromGravity;
        int nextAttack;
        CombatActor preferredTarget;
        bool keepPreferredTargetAfterAttack;
        CombatActor exclusiveStoryTarget;
        CombatActor retaliationTarget;
        float retaliateUntil;
        CombatActor reservedTarget;
        bool givingSpace, spaceAttempted;
        CombatActor spaceTarget;
        float spaceRemaining, spaceEndsAt, spacePauseUntil;
        static readonly Dictionary<CombatActor, EnemyCombatAI> attackers = new();
        static readonly Dictionary<CombatActor, float> nextOpening = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetCoordination() { attackers.Clear(); nextOpening.Clear(); }

        void Awake() { Actor = GetComponent<CombatActor>(); motor = GetComponent<CharacterController>(); }

        void OnEnable()
        {
            if (Actor == null) Actor = GetComponent<CombatActor>();
            Actor.Damaged += RespondToDamage;
        }

        void RespondToDamage(CombatActor source, int damage)
        {
            if (damage <= 0 || !CombatEnabled || !CanRetaliateAgainst(source)) return;
            ReleaseAttackTurn();
            ResetSpaceYield();
            if (!keepPreferredTargetAfterAttack || preferredTarget != source) preferredTarget = null;
            retaliationTarget = Target = source;
            retaliateUntil = Time.time + retaliationDuration;
            retargetClock = retaliationDuration;
        }

        bool CanRetaliateAgainst(CombatActor candidate)
        {
            if (candidate == null || exclusiveStoryTarget != null && candidate != exclusiveStoryTarget
                || !candidate.isActiveAndEnabled || candidate.IsDefeated || candidate.ControlLocked
                || Actor == null || !Actor.IsHostileTo(candidate)) return false;
            Vector3 delta = candidate.transform.position - transform.position;
            return delta.sqrMagnitude <= detectionRadius * detectionRadius
                && Mathf.Abs(delta.y) <= 1.25f && Actor.HasLineOfSight(candidate);
        }

        public void SetCombatEnabled(bool value)
        {
            ReleaseAttackTurn();
            if (Actor == null) Actor = GetComponent<CombatActor>();
            CombatEnabled = value;
            exclusiveStoryTarget = null;
            Target = null;
            preferredTarget = null;
            retaliationTarget = null;
            retaliateUntil = 0f;
            ResetSpaceYield();
            Actor.CancelAttack();
            Actor.Guarding = false;
            cooldown = value ? .3f : 0f;
            State = value ? Behaviour.Approach : Behaviour.Waiting;
        }

        public void ClearTarget()
        {
            ReleaseAttackTurn();
            Target = null;
            preferredTarget = null;
            retaliationTarget = null;
            retaliateUntil = 0f;
            ResetSpaceYield();
            Actor.CancelAttack();
            cooldown = .35f;
        }

        public void PreferOpeningTarget(CombatActor actor)
        {
            preferredTarget = actor != null && Actor.IsHostileTo(actor) && !actor.IsDefeated ? actor : null;
            keepPreferredTargetAfterAttack = false;
            Target = preferredTarget;
            retargetClock = .75f;
        }

        public void SetEncounterTarget(CombatActor target, bool exclusive)
        {
            exclusiveStoryTarget = exclusive ? target : null;
            retaliationTarget = null;
            retaliateUntil = 0f;
            preferredTarget = target;
            keepPreferredTargetAfterAttack = true;
            retargetClock = 0f;
            ResetSpaceYield();
            // Cover can end during a windup. Keep its target for that attack.
            if (!Actor.IsAttacking) Target = target;
        }

        public void ResetBrain()
        {
            nextAttack = 0;
            verticalVelocity = 0f;
            groundedFromGravity = false;
            SetCombatEnabled(false);
        }

        void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f || Actor == null) return;
            if (!Actor.IsAttacking) ReleaseAttackTurn();
            if (Actor.IsHitPaused) return;
            if (Actor.IsDefeated) { State = Behaviour.Defeated; return; }
            if (!motor.enabled) return;
            if (Actor.ControlLocked) return;
            // Later approach/attack root moves can overwrite motor.isGrounded.
            if (groundedFromGravity && verticalVelocity < 0f) verticalVelocity = -2f;
            verticalVelocity += -22f * dt;
            groundedFromGravity = (motor.Move(Vector3.up * (verticalVelocity * dt)) & CollisionFlags.Below) != 0;
            if (!CombatEnabled) { State = Behaviour.Waiting; SetLocomotion(0f); return; }
            if (Actor.IsStunned) { State = Behaviour.Stagger; return; }
            if (Actor.IsAttacking)
            {
                CombatAttack attack = Actor.CurrentAttack;
                float firstHit = attack.activeStart, lastHit = attack.activeEnd;
                if (attack.hitWindows != null && attack.hitWindows.Length > 0)
                {
                    firstHit = float.PositiveInfinity;
                    lastHit = 0f;
                    foreach (var window in attack.hitWindows)
                    {
                        if (window == null) continue;
                        firstHit = Mathf.Min(firstHit, window.start);
                        lastHit = Mathf.Max(lastHit, window.end);
                    }
                }
                State = Actor.AttackElapsed < firstHit ? Behaviour.Windup : Actor.AttackElapsed <= lastHit ? Behaviour.Strike : Behaviour.Recovery;
                // Lock facing before the active frames so a late dodge remains useful.
                if (Target != null && Actor.AttackElapsed < firstHit * .55f) Face(Target.transform.position - transform.position, dt);
                cooldown = attackInterval;
                return;
            }
            cooldown = Mathf.Max(0f, cooldown - dt);
            retargetClock -= dt;
            if (preferredTarget != null && !CombatTargeting.IsValid(Actor, preferredTarget))
                preferredTarget = null;
            if (retaliationTarget != null && (Time.time >= retaliateUntil || !CanRetaliateAgainst(retaliationTarget)))
                retaliationTarget = null;
            if (exclusiveStoryTarget != null)
                Target = CombatTargeting.IsValid(Actor, exclusiveStoryTarget) ? exclusiveStoryTarget : null;
            else if (retaliationTarget != null) Target = retaliationTarget;
            else if (preferredTarget != null) Target = preferredTarget;
            else if (Target == null || !Target.isActiveAndEnabled || Target.IsDefeated || !Actor.IsHostileTo(Target) || retargetClock <= 0f)
            { SelectTarget(); retargetClock = .75f; }
            if (Target == null) { State = Behaviour.Waiting; SetLocomotion(0f); return; }
            Vector3 toward = Vector3.ProjectOnPlane(Target.transform.position - transform.position, Vector3.up);
            Face(toward, dt);
            float distance = toward.magnitude;
            // The attack branch above owns its complete clip. Only yield after
            // it finishes (or before a fresh attack), never cancel a live swing.
            if (GiveCloseContactSpace(toward, distance, dt)) return;
            if (distance > engageDistance)
            {
                State = Behaviour.Approach;
                if (Actor.Animation == null || !Actor.Animation.Ready || !Actor.Animation.HasMotion(CombatMotion.Walk))
                { SetLocomotion(0f); return; }
                Vector3 before = transform.position;
                Vector3 direction = AvoidObstruction(toward.normalized);
                motor.Move(direction * (Mathf.Min(moveSpeed, (distance - engageDistance) / Mathf.Max(.001f, dt)) * dt));
                SetLocomotion(Vector3.ProjectOnPlane(transform.position - before, Vector3.up).magnitude / Mathf.Max(.001f, dt));
            }
            else
            {
                State = cooldown > 0f ? Behaviour.Recovery : Behaviour.Approach;
                SetLocomotion(0f);
                if (cooldown <= 0f && Vector3.Angle(transform.forward, toward) < 25f && Actor.HasLineOfSight(Target)
                    && CanStartAttackTurn())
                {
                    CombatAttack chosen = NextAvailableAttack();
                    if (chosen != null && Actor.TryAttack(chosen))
                    {
                        ClaimAttackTurn();
                        nextAttack++;
                        spaceAttempted = false;
                        if (!keepPreferredTargetAfterAttack) preferredTarget = null;
                    }
                    else cooldown = .5f;
                }
            }
        }

        void ResetSpaceYield()
        {
            givingSpace = false;
            spaceAttempted = false;
            spaceTarget = null;
            spaceRemaining = spaceEndsAt = spacePauseUntil = 0f;
            SpacePathBlocked = false;
        }

        bool GiveCloseContactSpace(Vector3 toward, float distance, float dt)
        {
            if (spacePauseUntil > Time.time)
            { State = Behaviour.Recovery; SetLocomotion(0f); return true; }
            var targetMotor = Target.GetComponent<CharacterController>();
            if (targetMotor == null || !targetMotor.enabled) { ResetSpaceYield(); return false; }
            float contact = WorldRadius(motor) + WorldRadius(targetMotor) + closeContactBuffer;
            if (spaceTarget != Target || distance >= contact + giveSpaceDistance)
            { spaceAttempted = false; spaceTarget = Target; }
            if (!givingSpace)
            {
                // One attempt per attack/close approach. A blocked retreat must
                // not restart its pause forever and starve normal combat.
                if (distance >= contact || spaceAttempted) return false;
                SpacePathBlocked = false;
                spaceAttempted = true;
                givingSpace = true;
                spaceRemaining = giveSpaceDistance;
                spaceEndsAt = Time.time + .6f;
            }
            State = Behaviour.Recovery;
            if (Time.time >= spaceEndsAt || spaceRemaining <= .015f
                || distance >= contact + giveSpaceDistance * .75f)
            { EndSpaceYield(); return true; }

            // Stay on the current floor/small downward step. Gravity remains
            // active; this path never writes a transform or disables a collider.
            Vector3 away = distance > .01f ? -toward / distance : -transform.forward;
            float step = Mathf.Min(spaceRemaining, 1.1f * dt, .08f);
            Vector3 direction = Vector3.zero;
            foreach (float angle in SpaceAngles)
            {
                Vector3 candidate = Quaternion.Euler(0f, angle, 0f) * away;
                if (SafeSpacePath(candidate, Mathf.Max(.18f, step + .06f)))
                { direction = candidate; break; }
            }
            if (direction.sqrMagnitude < .01f)
            {
                // No safe exit: wait, then retry rather than forcing through a
                // body/wall or attacking repeatedly against the pinned player.
                SpacePathBlocked = true;
                EndSpaceYield();
                return true;
            }
            Vector3 before = transform.position;
            motor.Move(direction * step);
            float moved = Vector3.ProjectOnPlane(transform.position - before, Vector3.up).magnitude;
            spaceRemaining -= moved;
            SetLocomotion(moved / Mathf.Max(.001f, dt));
            if (moved < step * .2f)
            { SpacePathBlocked = true; EndSpaceYield(); }
            return true;
        }

        static readonly float[] SpaceAngles = { 0f, 45f, -45f, 70f, -70f };

        void EndSpaceYield()
        {
            givingSpace = false;
            spacePauseUntil = Time.time + giveSpacePause;
            cooldown = Mathf.Max(cooldown, giveSpacePause);
            SetLocomotion(0f);
        }

        static float WorldRadius(CharacterController controller)
        {
            Vector3 scale = controller.transform.lossyScale;
            return controller.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z));
        }

        bool SafeSpacePath(Vector3 direction, float distance)
        {
            Vector3 center = transform.TransformPoint(motor.center);
            float radius = WorldRadius(motor);
            float half = Mathf.Max(radius, motor.height * Mathf.Abs(transform.lossyScale.y) * .5f);
            Vector3 ends = Vector3.up * (half - radius);
            // Slightly inset the query to avoid treating touching the floor as
            // a blocked horizontal path; the actual Move keeps the full capsule.
            float queryRadius = Mathf.Max(.05f, radius - .01f);
            foreach (RaycastHit hit in Physics.CapsuleCastAll(center - ends, center + ends,
                queryRadius, direction, distance, ~0, QueryTriggerInteraction.Ignore))
                if (!hit.transform.IsChildOf(transform)) return false;
            Vector3 destination = center + direction * distance;
            foreach (Collider hit in Physics.OverlapCapsule(destination - ends, destination + ends,
                queryRadius, ~0, QueryTriggerInteraction.Ignore))
                if (!hit.transform.IsChildOf(transform)) return false;

            float feetY = center.y - half;
            Vector3 side = Vector3.Cross(Vector3.up, direction) * (radius * .65f);
            return SafeSpaceFooting(destination, feetY)
                && SafeSpaceFooting(destination + side, feetY)
                && SafeSpaceFooting(destination - side, feetY);
        }

        bool SafeSpaceFooting(Vector3 point, float feetY)
        {
            // A capsule resting on the rounded edge of a low bench may sit a
            // skin-width above its nominal step height. Include that margin,
            // while still rejecting stairs/ledges with a substantial drop.
            float maxDrop = Mathf.Min(.35f, Mathf.Max(.12f, motor.stepOffset + motor.skinWidth + .06f));
            point.y = feetY + .08f;
            float floor = float.NegativeInfinity;
            foreach (RaycastHit hit in Physics.RaycastAll(point, Vector3.down, maxDrop + .08f,
                ~0, QueryTriggerInteraction.Ignore))
            {
                if (hit.transform.IsChildOf(transform) || hit.collider.GetComponentInParent<CombatActor>() != null
                    || hit.normal.y < Mathf.Cos(motor.slopeLimit * Mathf.Deg2Rad)) continue;
                floor = Mathf.Max(floor, hit.point.y);
            }
            return !float.IsNegativeInfinity(floor) && floor >= feetY - maxDrop && floor <= feetY + .08f;
        }

        bool CanStartAttackTurn()
        {
            if (!coordinateGruntAttacks || Actor.Role != CombatRole.Grunt || Target == null) return true;
            // A grunt outside the player's view may approach, but must not begin
            // a fresh blindside swing. Already telegraphed attacks still finish.
            if (Target.Role == CombatRole.Player && Camera.main != null)
            {
                Vector3 viewport = Camera.main.WorldToViewportPoint(transform.position + Vector3.up);
                if (viewport.z <= Camera.main.nearClipPlane || viewport.x < -.05f || viewport.x > 1.05f
                    || viewport.y < -.1f || viewport.y > 1.1f) return false;
            }
            if (attackers.TryGetValue(Target, out var other))
            {
                bool stillAttacking = other != null && other.isActiveAndEnabled && other.CombatEnabled
                    && other.Actor != null && !other.Actor.IsDefeated && !other.Actor.ControlLocked
                    && other.Actor.IsAttacking;
                if (stillAttacking && other != this) return false;
                if (!stillAttacking)
                {
                    // The previous actor may finish in LateUpdate, before its AI
                    // gets another Update. Release it BEFORE checking the gap so
                    // a different AI's earlier Update cannot steal the turn.
                    if (other != null) other.ReleaseAttackTurn();
                    if (attackers.ContainsKey(Target))
                    {
                        attackers.Remove(Target);
                        nextOpening[Target] = Time.time + sharedAttackGap;
                    }
                }
            }
            if (nextOpening.TryGetValue(Target, out float opensAt))
            {
                if (Time.time < opensAt) return false;
                nextOpening.Remove(Target);
            }
            return true;
        }

        void ClaimAttackTurn()
        {
            if (!coordinateGruntAttacks || Actor.Role != CombatRole.Grunt || Target == null) return;
            attackers[Target] = this;
            reservedTarget = Target;
        }

        void ReleaseAttackTurn()
        {
            if (object.ReferenceEquals(reservedTarget, null)) return;
            if (attackers.TryGetValue(reservedTarget, out var owner) && owner == this)
            {
                attackers.Remove(reservedTarget);
                if (reservedTarget != null) nextOpening[reservedTarget] = Time.time + sharedAttackGap;
            }
            reservedTarget = null;
        }

        void OnDisable()
        {
            ReleaseAttackTurn();
            retaliationTarget = null;
            retaliateUntil = 0f;
            if (Actor != null) Actor.Damaged -= RespondToDamage;
        }
        void OnDestroy()
        {
            ReleaseAttackTurn();
            if (object.ReferenceEquals(Actor, null)) return;
            attackers.Remove(Actor);
            nextOpening.Remove(Actor);
        }

        void SelectTarget()
        {
            float nearest = detectionRadius * detectionRadius;
            Target = null;
            foreach (CombatActor other in CombatActor.Actors)
            {
                if (!Actor.IsHostileTo(other) || other.IsDefeated || !other.isActiveAndEnabled || other.ControlLocked) continue;
                float distance = (other.transform.position - transform.position).sqrMagnitude;
                if (distance < nearest) { nearest = distance; Target = other; }
            }
        }

        CombatAttack NextAvailableAttack()
        {
            if (attacks == null || attacks.Length == 0 || Actor.Animation == null || !Actor.Animation.Ready) return null;
            for (int i = 0; i < attacks.Length; i++)
            {
                CombatAttack attack = attacks[(nextAttack + i) % attacks.Length];
                if (attack != null && Actor.Animation.HasMotion(attack.motion)) return attack;
            }
            return null;
        }

        void SetLocomotion(float speed)
        {
            if (Actor.Animation != null && Actor.Animation.Ready && !Actor.IsAttacking && !Actor.IsStunned && !Actor.IsDefeated)
                Actor.Animation.SetLocomotion(speed, CombatEnabled);
        }

        void Face(Vector3 toward, float dt)
        {
            toward = Vector3.ProjectOnPlane(toward, Vector3.up);
            if (toward.sqrMagnitude > .001f)
                transform.rotation = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(toward), turnSpeed * dt);
        }

        Vector3 AvoidObstruction(Vector3 direction)
        {
            Vector3 origin = transform.position + Vector3.up * .65f;
            foreach (RaycastHit hit in Physics.SphereCastAll(origin, motor.radius * .8f, direction, .8f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (hit.transform.IsChildOf(transform) || hit.collider.GetComponentInParent<CombatActor>() != null) continue;
                Vector3 tangent = Vector3.ProjectOnPlane(direction, hit.normal);
                tangent.y = 0f;
                if (tangent.sqrMagnitude < .01f) tangent = Vector3.Cross(Vector3.up, hit.normal);
                return tangent.normalized;
            }
            return direction;
        }
    }
}
