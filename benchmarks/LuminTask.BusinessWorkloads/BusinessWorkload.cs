using System;

namespace LuminTaskBenchmarks
{
    public enum BusinessScenario
    {
        Order,
        Mixed,
        FanOut,
        Frame
    }

    public static class BusinessWorkload
    {
        public const int OrderInventory = 7;
        public const int OrderPayment = 3;
        public const int MixedQuote = 11;
        public const int MixedValidate = 13;
        public const int MixedCommit = 17;
        public const int FrameCount = 3;

        public static int Prepare(int inventory) => inventory * 2 + 1;
        public static int Confirm(int payment) => payment * 3;
        public static bool IsRemote(int index) => (index & 3) == 0;
        public static int MixedResult(int quote, int validation, int commit) =>
            (quote * 7 + validation) * 3 + commit;
        public static int LeftInput(int index) => 101 + index;
        public static int RightInput(int index) => 151 + index;
        public static int LeftResult(int value) => value * 3 - 2;
        public static int RightResult(int value) => value * 5 + 7;
        public static int Join(int left, int right) => (left * 31) ^ right;
        public static int FirstDelay(int index) => 1 + (index & 1);
        public static int SecondDelay(int index) => FrameCount - FirstDelay(index);
        public static int FrameResult(int index, int first) => index * 17 + first * 23;

        public static int Expected(BusinessScenario scenario, int width)
        {
            int total = 0;
            for (int i = 0; i < width; i++)
            {
                switch (scenario)
                {
                    case BusinessScenario.Order:
                        total += Prepare(OrderInventory) + Confirm(OrderPayment);
                        break;
                    case BusinessScenario.Mixed:
                        total += MixedResult(MixedQuote, MixedValidate, MixedCommit);
                        break;
                    case BusinessScenario.FanOut:
                        total += Join(LeftResult(LeftInput(i)), RightResult(RightInput(i)));
                        break;
                    case BusinessScenario.Frame:
                        total += FrameResult(i, FirstDelay(i));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(scenario));
                }
            }
            return total;
        }
    }
}
