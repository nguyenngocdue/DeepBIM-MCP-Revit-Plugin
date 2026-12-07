namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    /// <summary>Unit helpers testable without Revit API.</summary>
    public static class PrecastAnnotationUnits
    {
        public const double MmPerFoot = 304.8;

        public static double FeetToMm(double feet) => feet * MmPerFoot;

        public static double MmToFeet(double mm) => mm / MmPerFoot;

        /// <summary>
        /// Paper distance (mm on sheet) → model feet at a given view scale (e.g. 50 means 1:50).
        /// </summary>
        public static double PaperMmToModelFeet(double paperMm, double scaleDenominator)
        {
            if (scaleDenominator <= 0) scaleDenominator = 1;
            return MmToFeet(paperMm * scaleDenominator);
        }

        public static double ModelFeetToPaperMm(double modelFeet, double scaleDenominator)
        {
            if (scaleDenominator <= 0) scaleDenominator = 1;
            return FeetToMm(modelFeet) / scaleDenominator;
        }

        public static bool SegmentsMatch(
            IReadOnlyList<double> expectedMm,
            IReadOnlyList<double> actualMm,
            double toleranceMm,
            out bool reversed)
        {
            reversed = false;
            if (expectedMm == null || actualMm == null) return false;
            if (expectedMm.Count != actualMm.Count) return false;
            if (expectedMm.Count == 0) return true;

            bool forward = true;
            for (int i = 0; i < expectedMm.Count; i++)
            {
                if (Math.Abs(expectedMm[i] - actualMm[i]) > toleranceMm)
                {
                    forward = false;
                    break;
                }
            }
            if (forward) return true;

            bool backward = true;
            for (int i = 0; i < expectedMm.Count; i++)
            {
                if (Math.Abs(expectedMm[i] - actualMm[actualMm.Count - 1 - i]) > toleranceMm)
                {
                    backward = false;
                    break;
                }
            }
            if (backward)
            {
                reversed = true;
                return true;
            }

            return false;
        }
    }
}
