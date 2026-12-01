using System.Text;

namespace LuminThread.Benchmarks;

internal static class DeviceRun
{
    internal static string Start(string arguments, string directory, string flavor, Action<string> status)
    {
        string[] fields = arguments.Split(',');
        if (fields.Length != 10 || !Guid.TryParseExact(fields[0], "N", out _))
            throw new ArgumentException("Invalid matrix launch arguments.");
        string host = Encoding.UTF8.GetString(Convert.FromBase64String(fields[1]));
        string output = Path.Combine(directory, fields[0] + ".json");
        var options = MatrixOptions.Parse(fields.AsSpan(2));
        new Thread(() =>
        {
            try
            {
                int result = MatrixRunner.RunToFile(options, output, host, flavor);
                status(result == 0 ? "Benchmark complete" : "Benchmark reported violations");
            }
            catch (Exception error)
            {
                File.WriteAllText(output + ".error.tmp", error.ToString());
                File.Move(output + ".error.tmp", output + ".error", overwrite: true);
                status(error.Message);
            }
        }) { IsBackground = true }.Start();
        return $"Running {options.Workload} with {options.Workers} workers";
    }
}
