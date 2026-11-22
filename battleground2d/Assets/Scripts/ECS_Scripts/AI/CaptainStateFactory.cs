    /// <summary>
    /// Answers exactly one question: "How is my formation doing?"
    /// It never decides what order to execute or what behavior to run.
    /// Tune the thresholds freely; the shape of the method should stay stable.
    /// </summary>
    public static class CaptainStateFactory
    {
        public static FormationCaptainState DetermineState(
            float control,
            float intensity,
            float morale,
            int aliveUnits,
            int initialUnitCount)
        {

        bool hasHeavyLosses = initialUnitCount > 0 &&
    (float)aliveUnits / initialUnitCount <= 0.60f;
        bool isAboutToBreak = initialUnitCount > 0 &&
    (float)aliveUnits / initialUnitCount <= 0.15f;

        if (aliveUnits <= 0)
            return FormationCaptainState.Broken;

        if (isAboutToBreak && control <= -0.25f)
            return FormationCaptainState.Broken;

        // Existing Collapsing check follows.

        //if (morale <= 0.15f)
        //{
        //    return FormationCaptainState.Broken;
        //}


        if (control <= -0.75f && hasHeavyLosses)
            return FormationCaptainState.Collapsing;

        if (control <= -0.25f)
            {
                return FormationCaptainState.Pressured;
            }

            if (control >= 0.65f)
            {
                return FormationCaptainState.Winning;
            }

            if (control >= 0.20f)
            {
                return FormationCaptainState.SlightEdge;
            }

        if (intensity <= 0.05f)
        {
            return FormationCaptainState.Idle;
        }

        return FormationCaptainState.Holding;
        }
    }
