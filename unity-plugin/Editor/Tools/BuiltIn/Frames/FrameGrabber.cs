using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Takes the picture of the frame a <see cref="FrameHook"/> callback is in. In Play Mode that is the composed
    /// Game view, read at the end of the same frame (with all UI), as the screenshot tool does. Measured: the end of
    /// frame comes only when the Game view draws the frame. In batch mode, or with its tab hidden, it never does; the
    /// Editor may run a player frame without drawing it (seen once, right after a window focus change); and reading
    /// the Game view at any other moment gives an error or another window's pixels. So a frame whose end has not come
    /// by the next frame counts as not drawn, and after <see cref="MaxMissedFrames"/> of them in a row the main camera
    /// is rendered instead, right in the callback (same frame, but without Screen Space - Overlay UI). Outside Play
    /// Mode it is always the main camera. All calls come from the main thread; the textures handed out belong to the
    /// receiver.
    /// </summary>
    internal sealed class FrameGrabber : IDisposable
    {
        /// <summary>This many frames in a row without an end of frame: the Game view is not being drawn at all.</summary>
        public const int MaxMissedFrames = 5;

        enum Source
        {
            Unknown,
            GameView,
            Camera,
        }

        readonly bool _acceptLater;
        readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        // Batch mode has no Game view at all.
        Source _source = Application.isBatchMode ? Source.Camera : Source.Unknown;
        bool _awaiting;             // an end-of-frame wait is out
        Action<Texture2D> _request; // the grab waiting for that end of frame
        int _requestFrame, _missed, _skipped, _lateFrames;
        bool _lastFromCamera, _disposed;
        Vector2Int? _cameraSize;

        /// <param name="acceptLater">
        /// What to do with a grab whose frame the Game view did not draw. True keeps it for the next frame that is
        /// drawn (one picture matters more than its exact frame; see <see cref="Describe"/>). False drops it and
        /// counts it in <see cref="TakeSkipped"/>: a recording must not label a frame with another one's picture.
        /// </param>
        public FrameGrabber(bool acceptLater) => _acceptLater = acceptLater;

        /// <summary>The source is settled: a grab gives the picture of its own frame, or is reported as skipped.</summary>
        public bool Ready => _source != Source.Unknown || !Application.isPlaying;

        /// <summary>The Game view was drawn before but has stopped (its tab got hidden): the camera has taken over.</summary>
        public bool Stalled { get; private set; }

        /// <summary>Why the last grab gave no picture.</summary>
        public string Error { get; private set; }

        public bool FromGameView => _source == Source.GameView;

        /// <summary>Where the last picture came from, for the reply.</summary>
        public string Describe()
        {
            var later = _lateFrames > 0 ? $"taken {_lateFrames} frame{(_lateFrames == 1 ? "" : "s")} later: the Game view did not draw that frame" : null;
            if (!Application.isPlaying) return "main camera (Edit Mode: no Screen Space - Overlay UI)";
            if (!_lastFromCamera) return "Game view" + (later == null ? "" : $" ({later})");
            return "main camera (the Game view is not being drawn: hidden tab or batch mode; no Screen Space - Overlay UI" +
                   (later == null ? "" : "; " + later) + ")";
        }

        /// <summary>Grabs dropped since the last call because the Game view did not draw their frame.</summary>
        public int TakeSkipped()
        {
            var skipped = _skipped;
            _skipped = 0;
            return skipped;
        }

        /// <summary>Call first in every frame callback: settles what the previous frame left open.</summary>
        public void OnFrame()
        {
            if (!Application.isPlaying || _source == Source.Camera) return;
            if (!_awaiting)
            {
                if (_source == Source.Unknown) AwaitEndOfFrame(); // the probe; a Grab in this frame shares it
                return;
            }

            // The previous frame did not reach its end of frame: the Game view did not draw it. The wait stays out and
            // ends with the next frame that is drawn.
            if (++_missed >= MaxMissedFrames)
            {
                Stalled = _source == Source.GameView;
                _source = Source.Camera;
            }
            if (_request == null) return;
            if (!_acceptLater)
            {
                _request = null;
                _skipped++;
            }
            else if (_source == Source.Camera)
            {
                _lateFrames = Time.frameCount - _requestFrame;
                Deliver(RenderCamera(), true);
            }
        }

        /// <summary>
        /// Call inside a frame callback, after <see cref="OnFrame"/>, at most once per frame. <paramref name="deliver"/>
        /// gets the full-size picture of this frame (null if there is none, see <see cref="Error"/>): at once for the
        /// camera, at the end of the frame for the Game view.
        /// </summary>
        public void Grab(Action<Texture2D> deliver)
        {
            _request = deliver;
            _requestFrame = Time.frameCount;
            _lateFrames = 0;
            if (!Application.isPlaying || _source == Source.Camera) Deliver(RenderCamera(), true);
            else AwaitEndOfFrame();
        }

        /// <summary>
        /// The end of frame of a pending grab is not coming and neither is another frame (the game is paused on the
        /// grabbed frame, or stuck): hand over the camera's picture, which still shows that frame.
        /// </summary>
        public void GiveUp()
        {
            if (_request != null) Deliver(RenderCamera(), true);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _request = null;
            _cancel.Cancel();
            _cancel.Dispose();
        }

        void Deliver(Texture2D picture, bool fromCamera)
        {
            var request = _request;
            _request = null;
            _lastFromCamera = fromCamera;
            request?.Invoke(picture);
        }

        void AwaitEndOfFrame()
        {
            if (_awaiting) return;
            _awaiting = true;
            _ = EndOfFrame(_cancel.Token);
        }

        async Task EndOfFrame(CancellationToken token)
        {
            try
            {
                await Awaitable.EndOfFrameAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (_disposed) return;
            _awaiting = false;
            _missed = 0;
            if (_source == Source.Unknown) _source = Source.GameView;
            // Nothing asked for this frame, or the camera has taken over meanwhile.
            if (_request == null || _source != Source.GameView) return;

            _lateFrames = Time.frameCount - _requestFrame;
            if (_lateFrames != 0 && !_acceptLater)
            {
                // Drawn, but a later frame than the one asked for.
                _request = null;
                _skipped++;
                return;
            }

            Texture2D picture = null;
            // Reading the Game view while Play Mode ends logs an error instead of returning a picture.
            if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Error = "Play Mode ended before the frame was drawn";
            }
            else
            {
                try
                {
                    picture = ScreenCapture.CaptureScreenshotAsTexture();
                    if (picture == null) Error = "The Game view gave no picture at the end of the frame";
                }
                catch (Exception e)
                {
                    Error = $"Capturing the Game view failed: {e.Message}";
                }
            }
            Deliver(picture, false);
        }

        Texture2D RenderCamera()
        {
            var camera = Camera.main;
            if (camera == null)
            {
                Error = "No enabled camera tagged MainCamera to render (the Game view itself is not being drawn)";
                return null;
            }
            try
            {
                // The size of the first picture stays: without a Game view the size may change in the first frames of
                // Play Mode, and a recording must not change size midway because of that.
                _cameraSize ??= GameScreen.Size;
                return ScreenshotTool.Render(camera, _cameraSize.Value);
            }
            catch (Exception e)
            {
                Error = $"Rendering camera '{camera.name}' failed: {e.Message}";
                return null;
            }
        }
    }
}
