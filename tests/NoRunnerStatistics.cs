using System.Runtime.CompilerServices;

/// <summary>
/// The test platform sends usage statistics to Microsoft from inside the test process, with HttpClient, 30 seconds after
/// the start. The tests record every HTTP request of their process, so that request appeared in whichever test was
/// running and made it fail now and then. A module initializer switches it off for every way to start the tests.
/// </summary>
internal static class NoRunnerStatistics
{
    [ModuleInitializer]
    internal static void SwitchOff() => Environment.SetEnvironmentVariable("TESTINGPLATFORM_TELEMETRY_OPTOUT", "1");
}
