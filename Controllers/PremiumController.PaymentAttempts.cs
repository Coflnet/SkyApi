using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Model;
using PaymentApiException = Coflnet.Payments.Client.Client.ApiException;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Coflnet.Sky.Api.Controller;

public partial class PremiumController
{
    private static readonly Regex AttemptReference = new(@"^[A-Za-z0-9_:@.+-]{5,128}\z", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Lists the signed-in user's recent payment attempts, newest first.
    /// </summary>
    /// <param name="limit">How many attempts to return, 1 to 20</param>
    /// <response code="200">The attempts of the last 30 days.</response>
    /// <response code="401">The user is unauthenticated.</response>
    [HttpGet("premium/payments", Name = "getApiPremiumPayments")]
    [Authorize]
    [ProducesResponseType<List<PaymentAttemptStatus>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<List<PaymentAttemptStatus>>> GetPaymentAttempts(int limit = 10)
        => ForwardAttempt(userId => topUpApi.TopUpAttemptsUUserIdGetAsync(userId, Math.Clamp(limit, 1, 20)));

    /// <summary>
    /// Looks up a payment attempt belonging to the signed-in user.
    /// </summary>
    /// <param name="reference">The reference of the attempt, for example a PayPal order id</param>
    /// <response code="200">The attempt.</response>
    /// <response code="400">The reference has an invalid format.</response>
    /// <response code="401">The user is unauthenticated.</response>
    /// <response code="404">There is no such attempt for the user.</response>
    [HttpGet("premium/payments/{reference}", Name = "getApiPremiumPaymentsReference")]
    [Authorize]
    [ProducesResponseType<PaymentAttemptStatus>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PaymentAttemptStatus>> GetPaymentAttempt(string reference)
    {
        if (!AttemptReference.IsMatch(reference ?? ""))
            return BadRequest();
        try
        {
            return await ForwardAttempt(userId => topUpApi.TopUpAttemptsUUserIdReferenceGetAsync(userId, reference));
        }
        catch (PaymentApiException e) when (e.ErrorCode == 404)
        {
            return NotFound();
        }
    }

    private async Task<ActionResult<T>> ForwardAttempt<T>(Func<string, Task<T>> request)
    {
        var user = await GetUserOrDefault(authenticatedOnly: true);
        if (user == null)
            return Unauthorized();

        try
        {
            return Ok(await request(user.Id.ToString(CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is not PaymentApiException { ErrorCode: 404 })
        {
            ForwardPaymentErrors(ex);
            throw;
        }
    }
}
