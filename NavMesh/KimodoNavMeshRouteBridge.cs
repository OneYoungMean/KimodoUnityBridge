#if KIMODO_HAS_AI_NAVIGATION

using System.Collections.Generic;
using Unity.AI.Navigation;
using UnityEngine;
using UnityEngine.AI;

namespace KimodoBridge.NavMesh
{
    /// <summary>
    /// Converts a NavMeshAgent route into Kimodo world-space animation targets.
    /// This optional assembly is compiled only when com.unity.ai.navigation is
    /// installed and its version define is active.
    /// </summary>
    [AddComponentMenu("Kimodo/NavMesh Route Bridge")]
    [RequireComponent(typeof(NavMeshAgent))]
    public sealed class KimodoNavMeshRouteBridge : MonoBehaviour
    {
        [Header("NavMesh")]
        [SerializeField] private NavMeshAgent agent;
        [SerializeField, Min(0.02f)] private float pathRefreshInterval = 0.15f;
        [SerializeField, Min(0f)] private float waypointArrivalThreshold = 0.1f;

        [Header("Kimodo")]
        [SerializeField] private KimodoCliMotionRoutePlanner routePlanner;
        [SerializeField] private string locomotionPrompt = "walk forward along the planned route";
        [SerializeField] private bool useKimodoRootMotion;
        [SerializeField] private bool logRouteDispatch;

        private readonly List<Vector2> routeBuffer = new List<Vector2>();
        private Vector3 lastRequestedDestination;
        private int lastCornerCount = -1;
        private int lastPathHash;
        private float nextPathRefreshTime;
        private bool hasRequestedDestination;

        public bool HasRequestedDestination => hasRequestedDestination;
        public bool IsKimodoRouteActive => routePlanner != null && routePlanner.RouteActive;
        public bool DrivesAnimator => useKimodoRootMotion && IsKimodoRouteActive;

        private void Reset()
        {
            agent = GetComponent<NavMeshAgent>();
            routePlanner = GetComponent<KimodoCliMotionRoutePlanner>();
        }

        private void Awake()
        {
            if (agent == null)
            {
                agent = GetComponent<NavMeshAgent>();
            }

            if (routePlanner == null)
            {
                routePlanner = GetComponent<KimodoCliMotionRoutePlanner>();
            }
        }

        private void Update()
        {
            if (Time.time < nextPathRefreshTime || !hasRequestedDestination)
            {
                return;
            }

            nextPathRefreshTime = Time.time + pathRefreshInterval;
            DispatchCurrentPathIfChanged();
        }

        /// <summary>
        /// Sets the NavMesh destination and lets the bridge dispatch its route.
        /// </summary>
        public bool SetDestination(Vector3 worldTarget)
        {
            if (agent == null || !agent.enabled || !agent.isOnNavMesh)
            {
                return false;
            }

            NavMeshHit hit;
            if (!UnityEngine.AI.NavMesh.SamplePosition(worldTarget, out hit, 2f, agent.areaMask) ||
                !agent.SetDestination(hit.position))
            {
                return false;
            }

            lastRequestedDestination = hit.position;
            hasRequestedDestination = true;
            lastCornerCount = -1;
            lastPathHash = 0;
            nextPathRefreshTime = Time.time;
            return true;
        }

        /// <summary>
        /// Forces the current path to be sent again after a dynamic bake.
        /// </summary>
        public void RefreshRoute()
        {
            lastCornerCount = -1;
            lastPathHash = 0;
            nextPathRefreshTime = Time.time;
        }

        private void DispatchCurrentPathIfChanged()
        {
            if (agent == null || !agent.enabled || !agent.hasPath || agent.pathPending || routePlanner == null)
            {
                return;
            }

            Vector3[] corners = agent.path.corners;
            if (corners == null || corners.Length < 2)
            {
                return;
            }

            int pathHash = 17;
            for (int i = 0; i < corners.Length; i++)
            {
                pathHash = pathHash * 31 + corners[i].GetHashCode();
            }

            if (corners.Length == lastCornerCount && pathHash == lastPathHash &&
                Vector3.Distance(corners[corners.Length - 1], lastRequestedDestination) <= waypointArrivalThreshold)
            {
                return;
            }

            lastCornerCount = corners.Length;
            lastPathHash = pathHash;
            lastRequestedDestination = corners[corners.Length - 1];
            routeBuffer.Clear();

            for (int i = 1; i < corners.Length; i++)
            {
                routeBuffer.Add(new Vector2(corners[i].x, corners[i].z));
            }

            if (routeBuffer.Count == 0)
            {
                return;
            }

            string result = routePlanner.AnimateRoute(locomotionPrompt, routeBuffer);
            if (logRouteDispatch)
            {
                Debug.Log("[KimodoNavMeshRouteBridge] " + result, this);
            }

            if (useKimodoRootMotion)
            {
                agent.updatePosition = false;
                agent.updateRotation = false;
            }
        }

        private void LateUpdate()
        {
            if (!useKimodoRootMotion || agent == null || !agent.enabled)
            {
                return;
            }

            agent.nextPosition = transform.position;
            if (routePlanner == null || !routePlanner.RouteActive)
            {
                agent.updatePosition = true;
                agent.updateRotation = true;
            }
        }

        /// <summary>
        /// Indicates whether this scene has an active NavMeshSurface from the
        /// optional Unity AI Navigation package.
        /// </summary>
        public bool HasActiveNavMeshSurface => NavMeshSurface.activeSurfaces.Count > 0;
    }
}

#endif
