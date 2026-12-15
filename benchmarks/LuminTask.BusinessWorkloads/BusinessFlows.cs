using System;
using static LuminTaskBenchmarks.BusinessWorkload;

#if BUSINESS_LUMIN
using LuminThread;
using Operation = LuminThread.LuminTask<int>;
using Input = System.UInt64;
using Driver = LuminTaskBenchmarks.LuminBusiness;
#elif BUSINESS_UNI
using Cysharp.Threading.Tasks;
using Operation = Cysharp.Threading.Tasks.UniTask<int>;
using Input = Cysharp.Threading.Tasks.UniTaskCompletionSource<int>;
using Driver = LuminTaskBenchmarks.UniBusiness;
#if !UNITY_2018_3_OR_NEWER
using FrameOperation = Cysharp.Threading.Tasks.UniTask;
using FrameInput = Cysharp.Threading.Tasks.UniTaskCompletionSource;
#endif
#else
using System.Threading.Tasks;
using Operation = System.Threading.Tasks.Task<int>;
using Input = System.Threading.Tasks.TaskCompletionSource<int>;
#if !UNITY_2018_3_OR_NEWER
using FrameOperation = System.Threading.Tasks.Task;
using FrameInput = System.Threading.Tasks.TaskCompletionSource;
#endif
#if BUSINESS_RUNTIME
using Driver = LuminTaskBenchmarks.RuntimeBusiness;
#else
using Driver = LuminTaskBenchmarks.TaskBusiness;
#endif
#endif

namespace LuminTaskBenchmarks
{
    // Each target compiles this file with its own async builder. The await graph,
    // input values and publication order stay the same across implementations.
#if BUSINESS_LUMIN
    public sealed class LuminBusiness : IDisposable
#elif BUSINESS_UNI
    public sealed class UniBusiness : IDisposable
#elif BUSINESS_RUNTIME
    public sealed class RuntimeBusiness : IDisposable
#else
    public sealed class TaskBusiness : IDisposable
#endif
    {
        private readonly Operation[] _jobs;
        private readonly Input[] _first, _second, _third;
        private readonly Operation _quote = Ready(MixedQuote);
        private readonly Operation _validation = Ready(MixedValidate);
        private readonly Operation _commit = Ready(MixedCommit);
#if !UNITY_2018_3_OR_NEWER
#if BUSINESS_LUMIN
        private ManagedPlayerLoop _loop = null!;
#else
        private FrameInput[] _due = null!;
        private int[] _countByTick = null!;
        private int _tick;
#endif
#endif

#if BUSINESS_LUMIN
        public LuminBusiness(int width)
#elif BUSINESS_UNI
        public UniBusiness(int width)
#elif BUSINESS_RUNTIME
        public RuntimeBusiness(int width)
#else
        public TaskBusiness(int width)
#endif
        {
            _jobs = new Operation[width];
            _first = new Input[width];
            _second = new Input[width];
            _third = new Input[width];
        }

        public int Run(BusinessScenario scenario, bool verify = false)
        {
            switch (scenario)
            {
                case BusinessScenario.Order: return RunOrder(verify);
                case BusinessScenario.Mixed: return RunMixed(verify);
                case BusinessScenario.FanOut: return RunFanOut(verify);
#if !UNITY_2018_3_OR_NEWER
                case BusinessScenario.Frame: return RunFrames(verify);
#endif
                default: throw new ArgumentOutOfRangeException(nameof(scenario));
            }
        }

        private int RunOrder(bool verify)
        {
            for (int i = 0; i < _jobs.Length; i++)
                _jobs[i] = Order(Pending(out _first[i]), Pending(out _second[i]));
            if (verify) CheckAll(completed: false, "inventory");
            for (int i = 0; i < _jobs.Length; i++) Publish(_first[i], OrderInventory);
            if (verify) CheckAll(completed: false, "payment");
            for (int i = 0; i < _jobs.Length; i++) Publish(_second[i], OrderPayment);
            return Collect(verify);
        }

        // Public so the CoreCLR harness can assert the selected compiler mode.
        public static async Operation Order(Operation inventory, Operation payment)
        {
            int subtotal = await PrepareOrder(inventory);
            int charge = await ConfirmOrder(payment);
            return subtotal + charge;
        }

        private static async Operation PrepareOrder(Operation inventory) => Prepare(await Fetch(inventory));
        private static async Operation Fetch(Operation input) => await input;
        private static async Operation ConfirmOrder(Operation payment) => Confirm(await payment);

        private int RunMixed(bool verify)
        {
            for (int i = 0; i < _jobs.Length; i++)
            {
                _jobs[i] = IsRemote(i)
                    ? Mixed(Pending(out _first[i]), Pending(out _second[i]), Pending(out _third[i]))
                    : Mixed(_quote, _validation, _commit);
            }
            if (verify) CheckLocalOnly("quote");
            for (int i = 0; i < _jobs.Length; i += 4) Publish(_first[i], MixedQuote);
            if (verify) CheckLocalOnly("validation");
            for (int i = 0; i < _jobs.Length; i += 4) Publish(_second[i], MixedValidate);
            if (verify) CheckLocalOnly("commit");
            for (int i = 0; i < _jobs.Length; i += 4) Publish(_third[i], MixedCommit);
            return Collect(verify);
        }

        private static async Operation Mixed(Operation quote, Operation validate, Operation commit)
        {
            int quoted = await quote;
            int validated = await validate;
            int committed = await commit;
            return MixedResult(quoted, validated, committed);
        }

        private int RunFanOut(bool verify)
        {
            for (int i = 0; i < _jobs.Length; i++)
                _jobs[i] = FanOut(Pending(out _first[i]), Pending(out _second[i]));
            if (verify) CheckAll(completed: false, "both branches");
            for (int i = 0; i < _jobs.Length; i++) Publish(_second[i], RightInput(i));
            if (verify) CheckAll(completed: false, "left branch");
            for (int i = 0; i < _jobs.Length; i++) Publish(_first[i], LeftInput(i));
            return Collect(verify);
        }

        private static async Operation FanOut(Operation left, Operation right)
        {
            var leftBranch = Left(left);
            var rightBranch = Right(right);
            int leftValue = await leftBranch;
            int rightValue = await rightBranch;
            return Join(leftValue, rightValue);
        }

        private static async Operation Left(Operation input) => LeftResult(await input);
        private static async Operation Right(Operation input) => RightResult(await input);

#if !UNITY_2018_3_OR_NEWER
        public void EnableFrames()
        {
#if BUSINESS_LUMIN
            _loop = new ManagedPlayerLoop();
            PlayerLoopHelper.SetStrategy(PlayerLoopTiming.Update, _loop);
#else
            _due = new FrameInput[(FrameCount + 1) * _jobs.Length];
            _countByTick = new int[FrameCount + 1];
#endif
        }

        private int RunFrames(bool verify)
        {
#if !BUSINESS_LUMIN
            _tick = 0;
#endif
            for (int i = 0; i < _jobs.Length; i++) _jobs[i] = Animate(i);
            if (verify) CheckAll(completed: false, "before first tick");
            for (int frame = 1; frame <= FrameCount; frame++)
            {
#if BUSINESS_LUMIN
                _loop.RunCore();
#else
                _tick = frame;
                int start = frame * _jobs.Length;
                int end = start + _countByTick[frame];
                _countByTick[frame] = 0;
                for (int i = start; i < end; i++)
                {
                    var input = _due[i];
                    _due[i] = null!;
#if BUSINESS_UNI
                    input.TrySetResult();
#else
                    input.SetResult();
#endif
                }
#endif
                if (verify) CheckAll(frame == FrameCount, "manual tick " + frame);
            }
            return Collect(verify);
        }

        private async Operation Animate(int index)
        {
            int first = FirstDelay(index);
#if BUSINESS_LUMIN
            await LuminTask.DelayFrame(first, PlayerLoopTiming.Update);
            await LuminTask.DelayFrame(SecondDelay(index), PlayerLoopTiming.Update);
#else
            await Delay(first);
            await Delay(SecondDelay(index));
#endif
            return FrameResult(index, first);
        }

#if !BUSINESS_LUMIN
        private FrameOperation Delay(int delay)
        {
            int target = _tick + delay;
            var source = new FrameInput();
            _due[target * _jobs.Length + _countByTick[target]++] = source;
            return source.Task;
        }
#endif
#endif

        public void Dispose()
        {
#if !UNITY_2018_3_OR_NEWER && BUSINESS_LUMIN
            _loop?.Dispose();
#endif
        }

        private int Collect(bool verify)
        {
            if (verify) CheckAll(completed: true, "before consumption");
            int checksum = 0;
            for (int i = 0; i < _jobs.Length; i++) checksum += _jobs[i].GetAwaiter().GetResult();
            return checksum;
        }

        private void CheckAll(bool completed, string stage)
        {
            for (int i = 0; i < _jobs.Length; i++) Check(i, completed, stage);
        }

        private void CheckLocalOnly(string stage)
        {
            for (int i = 0; i < _jobs.Length; i++) Check(i, !IsRemote(i), stage);
        }

        private void Check(int index, bool completed, string stage)
        {
            if (_jobs[index].GetAwaiter().IsCompleted != completed)
                throw new InvalidOperationException($"{typeof(Driver).Name}: unexpected completion of {index} at {stage}.");
        }

        private static Operation Ready(int value)
        {
#if BUSINESS_LUMIN
            return LuminTask.FromResult(value);
#elif BUSINESS_UNI
            return UniTask.FromResult(value);
#else
            return Task.FromResult(value);
#endif
        }

        private static Operation Pending(out Input source)
        {
#if BUSINESS_LUMIN
            return LuminTaskSource.Create<int>(out source);
#else
            source = new Input();
            return source.Task;
#endif
        }

        private static void Publish(Input source, int value)
        {
#if BUSINESS_LUMIN
            LuminTaskSource.SetResult(source, value);
#elif BUSINESS_UNI
            source.TrySetResult(value);
#else
            source.SetResult(value);
#endif
        }
    }
}
