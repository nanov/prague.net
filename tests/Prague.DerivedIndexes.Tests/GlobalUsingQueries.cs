namespace GlobalUsingProbe;

using Prague.Core;

/// <summary>
///   Outside the model's namespace, with no using of its own: <c>TicketCache</c> resolves only through the global
///   using in GlobalUsings.cs, which the generator has to see for the Seller index to be derived.
/// </summary>
public static class SellerQueries {
	public static FrozenQuery<NoArgs, Ticket> SoldBy(TicketCache tickets, string seller)
		=> tickets.Prepare().WithSeller(seller).BuildFrozen();
}
