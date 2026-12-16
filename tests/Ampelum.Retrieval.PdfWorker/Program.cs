// The test worker of plan 0029: the program IsolatedPdfLoader starts as `dotnet exec <this dll> read-pdf`.
using SignalGrid.Ampelum.Retrieval.Loaders;

if (args is not ["read-pdf"])
{
    return 1;
}

// The cancel test reads this file to know which process to look for.
if (Environment.GetEnvironmentVariable("PDFWORKER_PIDFILE") is { Length: > 0 } pidFile)
{
    File.WriteAllText(pidFile, Environment.ProcessId.ToString());
}

return await IsolatedPdfLoader.RunWorkerAsync(Console.OpenStandardInput(), Console.OpenStandardOutput());
