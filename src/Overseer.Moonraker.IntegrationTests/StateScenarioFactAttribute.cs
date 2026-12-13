namespace Overseer.Moonraker.IntegrationTests;

/// <summary>
/// A test that only runs when the physical printer is known to be in a specific state.
///
/// The idle and printing scenarios need opposite hardware states and the tests cannot transition the
/// printer between them, so running both unconditionally guarantees a failure. The scenario to
/// exercise is selected explicitly with the MOONRAKER_STATE_SCENARIO variable ("idle" or "printing");
/// when it is unset every such test is skipped.
/// </summary>
sealed class StateScenarioFactAttribute : FactAttribute
{
  public const string ScenarioVariable = "MOONRAKER_STATE_SCENARIO";

  public string Scenario { get; }

  public StateScenarioFactAttribute(string scenario)
  {
    Scenario = scenario;

    if (!string.Equals(Environment.GetEnvironmentVariable(ScenarioVariable), scenario, StringComparison.OrdinalIgnoreCase))
      Skip = $"Set {ScenarioVariable}={scenario} to run this hardware scenario.";
  }
}
