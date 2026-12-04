using UnityEngine;
using UnityEngine.Playables;

namespace KimodoBridge
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayableDirector))]
    public sealed class KimodoAutoOpenDirectorTimeline : MonoBehaviour
    {
        [SerializeField]
        [Tooltip("Skip the automatic Timeline opening behavior while the Editor is in Play Mode.")]
        private bool disableOnPlaying = true;

        public PlayableDirector Director => GetComponent<PlayableDirector>();
        public bool DisableOnPlaying => disableOnPlaying;

        public bool ShouldRunAutoOpenLogic
        {
            get
            {
                if (!isActiveAndEnabled)
                {
                    return false;
                }

                return !disableOnPlaying || !Application.isPlaying;
            }
        }
    }
}
