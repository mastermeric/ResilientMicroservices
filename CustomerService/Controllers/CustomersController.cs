using CustomerService.Chaos;
using CustomerService.Models;
using Microsoft.AspNetCore.Mvc;

namespace CustomerService.Controllers;

[ApiController]
[Route("api/customers")]
[ServiceFilter(typeof(ChaosFilter))]
public sealed class CustomersController : ControllerBase
{
    private static readonly IReadOnlyDictionary<int, string> Customers = new Dictionary<int, string>
    {
        [1] = "Pro Code Guide",
        [2] = "Support - Pro Code Guide",
        [3] = "Sanjay",
        [4] = "Sanjay - Pro Code Guide",
    };

    /// <summary>Looks a customer up by code.</summary>
    [HttpGet("{customerCode:int}")]
    [ProducesResponseType<CustomerDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<CustomerDto> Get(int customerCode)
        => Customers.TryGetValue(customerCode, out var name)
            ? new CustomerDto(customerCode, name)
            : NotFound();
}
