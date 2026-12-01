using LuminThread.Benchmarks;

if (args.Length < 2)
    throw new ArgumentException("Usage: <output.json> <host-label> [workload workers warmup-seconds window-seconds windows burst sample-every max-growth-bytes]");
var specification = MatrixOptions.Parse(args.AsSpan(2));
if (Environment.GetEnvironmentVariable("LUMINTASK_MATRIX_PIN") is { } count)
    MatrixRunner.PinWindows(int.Parse(count));
return MatrixRunner.RunToFile(specification, args[0], args[1]);
