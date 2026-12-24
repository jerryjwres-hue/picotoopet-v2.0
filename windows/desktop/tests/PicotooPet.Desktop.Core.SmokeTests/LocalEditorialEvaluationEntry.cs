namespace PicotooPet.Desktop.Core.SmokeTests;

// Engineering acceptance only. This restricted build excludes the ordinary smoke entry and
// every other test mode. There is no production credential, session, Worker or networking entry.
internal static class LocalEditorialEvaluationEntry
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                LocalEditorialReviewSmokeTests.RunEvaluation(interactive: true);
                return 0;
            }

            if (args.Length == 1 && args[0] == "--verify-evaluation-only")
            {
                LocalEditorialReviewSmokeTests.RunEvaluation(interactive: false);
                Console.WriteLine("LOCAL_EDITORIAL_EVALUATION_SAFE=PASS; FORMAL_RELEASE=NO; PRODUCTION_STARTUP=NO");
                return 0;
            }

            Console.Error.WriteLine("LOCAL_EDITORIAL_EVALUATION_ARGUMENT_REJECTED");
            return 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("LOCAL_EDITORIAL_EVALUATION_FAILED | " + error);
            return 1;
        }
    }
}
