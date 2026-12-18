using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TestSupport;

namespace OrderService.Tests;

public class OrderCreationTests
{
    private static readonly object ValidOrder = new { customerCode = 1, items = new[] { new { id = 10, name = "Widget" } } };

    [Fact]
    public async Task Create_returns_201_and_delivers_notification_with_idempotency_key()
    {
        using var factory = new OrderApiFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/orders", ValidOrder);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetInt32();
        Assert.Equal("Unchecked", body.GetProperty("customerStatus").GetString());
        Assert.EndsWith($"/api/Orders/{id}", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);

        await factory.Notification.WaitForCallsAsync(1);
        Assert.Equal($"order-created-{id}", factory.Notification.Requests[0].Headers["Idempotency-Key"]);
        Assert.Equal(0, factory.Customer.Calls); // write path doesn't depend on the Customer service
    }

    [Fact]
    public async Task Created_order_can_be_read_back()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = (_, _) => Task.FromResult(OrderApiFactory.CustomerJson());
        using var client = factory.CreateClient();

        var created = await (await client.PostAsJsonAsync("/api/orders", ValidOrder)).Content.ReadFromJsonAsync<JsonElement>();
        var fetched = await client.GetFromJsonAsync<JsonElement>($"/api/orders/{created.GetProperty("id").GetInt32()}");

        Assert.Equal("Widget", fetched.GetProperty("items")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Notification_service_being_down_does_not_fail_order_creation()
    {
        using var factory = new OrderApiFactory();
        factory.Notification.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.InternalServerError));
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/orders", ValidOrder);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Notification_delivery_is_retried_on_transient_failure()
    {
        using var factory = new OrderApiFactory();
        factory.Notification.Respond = (call, _) => Task.FromResult(call < 3
            ? StubHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable)
            : StubHttpMessageHandler.Status(HttpStatusCode.Accepted));
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/api/orders", ValidOrder);

        await factory.Notification.WaitForCallsAsync(3);
        // every retry carries the same key, so the Notification service can de-duplicate
        Assert.Single(factory.Notification.Requests.Select(r => r.Headers["Idempotency-Key"]).Distinct());
    }

    [Theory]
    [InlineData("""{"customerCode":1,"items":[]}""")]
    [InlineData("""{"customerCode":0,"items":[{"id":1,"name":"x"}]}""")]
    [InlineData("""{"customerCode":1,"items":[{"id":1,"name":""}]}""")]
    public async Task Invalid_requests_are_rejected_with_problem_details(string json)
    {
        using var factory = new OrderApiFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/api/orders", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
