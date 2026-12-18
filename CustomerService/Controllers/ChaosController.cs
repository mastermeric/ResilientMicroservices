using System.ComponentModel.DataAnnotations;
using CustomerService.Chaos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CustomerService.Controllers;

/// <summary>
/// Runtime fault-injection control. Returns 404 unless <c>Chaos:Enabled</c> is true,
/// so it is invisible in production.
/// </summary>
[ApiController]
[Route("api/chaos")]
public sealed class ChaosController(ChaosState state, IOptions<ChaosOptions> options) : ControllerBase
{
    public sealed record ChaosRequest(
        ChaosMode Mode,
        [Range(0.0, 1.0)] double FailureRate = 0.5,
        [Range(0, 120_000)] int LatencyMs = 5_000);

    [HttpGet]
    public ActionResult<ChaosSettings> Get()
        => options.Value.Enabled ? state.Current : NotFound();

    [HttpPut]
    public ActionResult<ChaosSettings> Put(ChaosRequest request)
    {
        if (!options.Value.Enabled)
        {
            return NotFound();
        }

        state.Set(new ChaosSettings(request.Mode, request.FailureRate, request.LatencyMs));
        return state.Current;
    }
}
