using System;
using System.Collections;
using UnityEngine;
using LiveKit.Internal;
using LiveKit.Proto;

namespace LiveKit
{
    /// <summary>
    /// An audio source which captures from the device's microphone.
    /// </summary>
    /// <remarks>
    /// Ensure microphone permissions are granted before calling <see cref="Start"/>.
    /// </remarks>
    sealed public class MicrophoneSource : RtcAudioSource
    {
        private const int PrewarmLengthSeconds = 10;
        private const int PrewarmSampleRate = 44100;
        private const float PrewarmTimeoutSeconds = 2f;

        private readonly GameObject _sourceObject;
        private readonly string _deviceName;
        private readonly bool _prewarmDefaultMicrophone;

        public override event Action<float[], int, int> AudioRead;

        private bool _disposed = false;
        private bool _started = false;
        private bool _isStarting = false;
        private int _startSequence = 0;

        public bool IsCapturing => _started;

        public bool IsStarting => _isStarting;

        /// <summary>
        /// Creates a new microphone source for the given device.
        /// </summary>
        /// <param name="deviceName">The name of the device to capture from. Use <see cref="Microphone.devices"/> to
        /// get the list of available devices.</param>
        /// <param name="sourceObject">The GameObject to attach the AudioSource to. The object must be kept in the scene
        /// for the duration of the source's lifetime.</param>
        /// <param name="audioSourceOptions">Options applied when constructing the local LiveKit audio source.</param>
        /// <param name="prewarmDefaultMicrophone">If true, primes Unity microphone capture using the sample path before starting the selected device.</param>
        public MicrophoneSource(
            string deviceName,
            GameObject sourceObject,
            AudioSourceOptions audioSourceOptions = null,
            bool prewarmDefaultMicrophone = false) : base(2, RtcAudioSourceType.AudioSourceMicrophone, audioSourceOptions)
        {
            _deviceName = deviceName;
            _sourceObject = sourceObject;
            _prewarmDefaultMicrophone = prewarmDefaultMicrophone;
        }

        /// <summary>
        /// Begins capturing audio from the microphone.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the microphone is not available or unauthorized.
        /// </exception>
        /// <remarks>
        /// Ensure microphone permissions are granted before calling this method
        /// by calling <see cref="Application.RequestUserAuthorization"/>.
        /// </remarks>
        public override void Start()
        {
            if (_started || _isStarting)
                return;

            if (!Application.HasUserAuthorization(mode: UserAuthorization.Microphone))
                throw new InvalidOperationException("Microphone access not authorized");

            base.Start();
            MonoBehaviourContext.OnApplicationPauseEvent += OnApplicationPause;
            _isStarting = true;
            int startSequence = ++_startSequence;
            MonoBehaviourContext.RunCoroutine(StartMicrophone(startSequence));
        }

        private IEnumerator StartMicrophone(int startSequence)
        {
            // Validate that the GameObject is still valid before starting
            if (_sourceObject == null)
            {
                Utils.Error("MicrophoneSource: GameObject is null, cannot start microphone");
                FinishStartAttempt(startSequence, success: false);
                yield break;
            }

            // Verify microphone is still authorized (could change during background)
            if (!Application.HasUserAuthorization(UserAuthorization.Microphone))
            {
                Utils.Error("MicrophoneSource: Microphone authorization lost");
                FinishStartAttempt(startSequence, success: false);
                yield break;
            }

            if (_prewarmDefaultMicrophone)
                yield return PrewarmMicrophoneCapture();

            if (!IsCurrentStartAttempt(startSequence))
                yield break;

            AudioClip clip = null;
            try
            {
                clip = Microphone.Start(
                    _deviceName,
                    loop: true,
                    lengthSec: 1,
                    frequency: (int)DefaultMicrophoneSampleRate
                );
            }
            catch (Exception e)
            {
                Utils.Error($"MicrophoneSource: Exception starting microphone: {e.Message}");
                FinishStartAttempt(startSequence, success: false);
                yield break;
            }

            if (clip == null)
            {
                Utils.Error("MicrophoneSource: Microphone.Start returned null, audio session may not be ready");
                FinishStartAttempt(startSequence, success: false);
                yield break;
            }

            if (!IsCurrentStartAttempt(startSequence))
            {
                CleanupAbandonedStartAttempt();
                yield break;
            }

            // Ensure no duplicate components exist before adding new ones.
            // This is important during app resume on iOS where components might not be
            // fully destroyed yet due to Unity's deferred Destroy().
            var existingSource = _sourceObject.GetComponent<AudioSource>();
            if (existingSource != null)
                UnityEngine.Object.DestroyImmediate(existingSource);

            var existingProbe = _sourceObject.GetComponent<AudioProbe>();
            if (existingProbe != null)
            {
                existingProbe.AudioRead -= OnAudioRead;
                UnityEngine.Object.DestroyImmediate(existingProbe);
            }

            var source = _sourceObject.AddComponent<AudioSource>();
            source.clip = clip;
            source.loop = true;

            var probe = _sourceObject.AddComponent<AudioProbe>();
            // Clear the audio data after it is read as to not play it through the speaker locally.
            probe.ClearAfterInvocation();
            probe.AudioRead += OnAudioRead;

            // Wait for microphone to actually start producing data with a timeout
            const float timeout = 2f;
            float elapsed = 0f;
            while (Microphone.GetPosition(_deviceName) <= 0 && elapsed < timeout)
            {
                yield return new WaitForSeconds(0.05f);
                elapsed += 0.05f;

                if (!IsCurrentStartAttempt(startSequence))
                {
                    CleanupAbandonedStartAttempt();
                    yield break;
                }
            }

            if (Microphone.GetPosition(_deviceName) <= 0)
            {
                Utils.Error($"MicrophoneSource: Microphone did not start producing data after {timeout}s");
                CleanupAbandonedStartAttempt();
                FinishStartAttempt(startSequence, success: false);
                yield break;
            }

            if (!IsCurrentStartAttempt(startSequence))
            {
                CleanupAbandonedStartAttempt();
                yield break;
            }

            source.Play();
            FinishStartAttempt(startSequence, success: true);
            Utils.Debug($"MicrophoneSource device='{_deviceName}' started successfully");
        }

        private IEnumerator PrewarmMicrophoneCapture()
        {
            Utils.Debug($"MicrophoneSource: prewarming default microphone length={PrewarmLengthSeconds}s sampleRate={PrewarmSampleRate}");

            AudioClip warmupClip = null;
            try
            {
                warmupClip = Microphone.Start(
                    null,
                    loop: true,
                    lengthSec: PrewarmLengthSeconds,
                    frequency: PrewarmSampleRate
                );
            }
            catch (Exception e)
            {
                Utils.Warning($"MicrophoneSource: prewarm start failed: {e.Message}");
                yield break;
            }

            if (warmupClip == null)
            {
                Utils.Warning("MicrophoneSource: prewarm Microphone.Start returned null");
                yield break;
            }

            float elapsed = 0f;
            while (Microphone.GetPosition(null) <= 0 && elapsed < PrewarmTimeoutSeconds)
            {
                yield return new WaitForSeconds(0.05f);
                elapsed += 0.05f;
            }

            if (Microphone.GetPosition(null) <= 0)
                Utils.Warning($"MicrophoneSource: prewarm microphone did not start within {PrewarmTimeoutSeconds}s");
            else
                Utils.Debug("MicrophoneSource: prewarm microphone ready");

            if (Microphone.IsRecording(null))
                Microphone.End(null);
        }

        /// <summary>
        /// Stops capturing audio from the microphone.
        /// </summary>
        public override void Stop()
        {
            if (!_started && !_isStarting)
                return;

            base.Stop();
            _startSequence++;
            _isStarting = false;
            _started = false;
            MonoBehaviourContext.RunCoroutine(StopMicrophone());
            MonoBehaviourContext.OnApplicationPauseEvent -= OnApplicationPause;
        }

        private IEnumerator StopMicrophone()
        {
            if (Microphone.IsRecording(_deviceName))
                Microphone.End(_deviceName);

            // Check if GameObject is still valid before trying to access components
            if (_sourceObject != null)
            {
                var probe = _sourceObject.GetComponent<AudioProbe>();
                if (probe != null)
                {
                    probe.AudioRead -= OnAudioRead;
                    UnityEngine.Object.Destroy(probe);
                }

                var source = _sourceObject.GetComponent<AudioSource>();
                if (source != null)
                    UnityEngine.Object.Destroy(source);
            }

            Utils.Debug($"MicrophoneSource device='{_deviceName}' stopped");
            yield return null;
        }

        private void OnAudioRead(float[] data, int channels, int sampleRate)
        {
            AudioRead?.Invoke(data, channels, sampleRate);
        }

        private void OnApplicationPause(bool pause)
        {
            if (!_started)
                return;

            if (pause)
            {
                // On iOS, when app goes to background, we should stop using audio resources
                // to avoid AVAudioSession interruption errors (FigCaptureSourceRemote -17281)
                MonoBehaviourContext.RunCoroutine(StopMicrophone());
            }
            else
            {
                // When resuming, restart the microphone
                MonoBehaviourContext.RunCoroutine(RestartMicrophone());
            }
        }

        private IEnumerator RestartMicrophone()
        {
            if (_isStarting)
                yield break;

            _isStarting = true;
            int startSequence = ++_startSequence;

            yield return StopMicrophone();

            // Wait for iOS audio session to be ready before attempting to restart.
            // On iOS, after app resumes from background, the audio session needs time to
            // recover from interruption. Poll for readiness instead of using arbitrary delay.
            yield return WaitForMicrophoneReady(startSequence);

            if (!IsCurrentStartAttempt(startSequence))
                yield break;

            yield return StartMicrophone(startSequence);
        }

        private IEnumerator WaitForMicrophoneReady(int startSequence)
        {
            // Wait for microphone devices to become available again after iOS audio session interruption.
            // This is more reliable than a fixed delay because we wait for actual system readiness.
            const float timeout = 2f;
            float elapsed = 0f;

            // On iOS, Microphone.devices may be empty immediately after resume while
            // AVAudioSession is recovering from interruption. Wait until devices are available.
            while (Microphone.devices.Length == 0 && elapsed < timeout)
            {
                yield return new WaitForSeconds(0.05f);
                elapsed += 0.05f;

                if (!IsCurrentStartAttempt(startSequence))
                    yield break;
            }

            if (Microphone.devices.Length == 0)
            {
                Utils.Error($"MicrophoneSource: Microphone devices not available after {timeout}s timeout");
                FinishStartAttempt(startSequence, success: false);
                yield break;
            }

            // Extra frame to ensure audio session is fully ready
            yield return null;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing) Stop();
            _disposed = true;
            base.Dispose(disposing);
        }

        ~MicrophoneSource()
        {
            Dispose(false);
        }

        private bool IsCurrentStartAttempt(int startSequence)
        {
            return _isStarting && startSequence == _startSequence;
        }

        private void FinishStartAttempt(int startSequence, bool success)
        {
            if (startSequence != _startSequence)
                return;

            _isStarting = false;
            _started = success;

            if (!success)
                MonoBehaviourContext.OnApplicationPauseEvent -= OnApplicationPause;
        }

        private void CleanupAbandonedStartAttempt()
        {
            if (Microphone.IsRecording(_deviceName))
                Microphone.End(_deviceName);

            if (_sourceObject == null)
                return;

            var probe = _sourceObject.GetComponent<AudioProbe>();
            if (probe != null)
            {
                probe.AudioRead -= OnAudioRead;
                UnityEngine.Object.Destroy(probe);
            }

            var source = _sourceObject.GetComponent<AudioSource>();
            if (source != null)
                UnityEngine.Object.Destroy(source);
        }
    }
}