using System.Collections.Generic;

namespace ProfileVerificationApi.Models
{
    public enum NsfwVerdict
    {
        Safe,
        Borderline,
        Explicit
    }

    /// <summary>Highest score the NSFW model produced for one label anywhere in the image.</summary>
    public sealed class NsfwLabelScore
    {
        public string Label { get; set; }
        public float Score { get; set; }
        /// <summary>Box in original image pixels: x, y, width, height.</summary>
        public int[] Box { get; set; }
    }

    public sealed class NsfwDetectionResult
    {
        public NsfwVerdict Verdict { get; set; }

        /// <summary>Highest score among the labels configured as explicit.</summary>
        public float MaxExplicitScore { get; set; }

        /// <summary>The explicit label that produced MaxExplicitScore (null when none scored).</summary>
        public string MaxExplicitLabel { get; set; }

        /// <summary>Per-label maximum scores above the model's detection floor (for logging/review).</summary>
        public IList<NsfwLabelScore> Labels { get; set; }
    }

    public sealed class DetectedFace
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public float Score { get; set; }

        /// <summary>Fraction of near-zero-gradient pixels in the face crop (high = flat, drawing-like).</summary>
        public double Flatness { get; set; }

        /// <summary>Distinct quantized colours / pixels in the face crop (low = few flat colours).</summary>
        public double ColorDiversity { get; set; }

        /// <summary>Why this candidate was rejected, or null if it counts as a real face.</summary>
        public string RejectReason { get; set; }
    }

    public sealed class FaceDetectionResult
    {
        public bool FaceDetected { get; set; }
        public int AcceptedFaceCount { get; set; }
        public IList<DetectedFace> Candidates { get; set; }
    }
}
