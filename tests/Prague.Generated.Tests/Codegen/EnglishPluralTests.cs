namespace Prague.Generated.Tests.Codegen;

using NUnit.Framework;
using Prague.Codegen;

/// <summary>The name of a <c>JoinMany</c> slot, by type name.</summary>
[TestFixture]
public class EnglishPluralTests {
	[TestCase("Book", "Books")]
	[TestCase("Category", "Categories")]
	[TestCase("Day", "Days")]
	[TestCase("Address", "Addresses")]
	[TestCase("Status", "Statuses")]
	[TestCase("Bus", "Buses")]
	[TestCase("Box", "Boxes")]
	[TestCase("Batch", "Batches")]
	[TestCase("Index", "Indexes")]
	[TestCase("Photo", "Photos")]
	[TestCase("Schema", "Schemas")]
	[TestCase("Roof", "Roofs")]
	[TestCase("Life", "Lives")]
	public void Regular(string name, string plural) => Assert.That(EnglishPlural.Of(name), Is.EqualTo(plural));

	[TestCase("Person", "People")]
	[TestCase("Child", "Children")]
	[TestCase("Woman", "Women")]
	[TestCase("Human", "Humans")]
	[TestCase("Superhuman", "Superhumans")]
	[TestCase("Specimen", "Specimens")]
	[TestCase("Salesman", "Salesmen")]
	[TestCase("Mouse", "Mice")]
	[TestCase("Bookshelf", "Bookshelves")]
	[TestCase("Hero", "Heroes")]
	[TestCase("Quiz", "Quizzes")]
	[TestCase("Analysis", "Analyses")]
	[TestCase("Matrix", "Matrices")]
	[TestCase("Criterion", "Criteria")]
	[TestCase("Alias", "Aliases")]
	[TestCase("Lens", "Lenses")]
	[TestCase("Epoch", "Epochs")]
	public void Irregular(string name, string plural) => Assert.That(EnglishPlural.Of(name), Is.EqualTo(plural));

	[TestCase("OrderLine", "OrderLines")]
	[TestCase("SalesPerson", "SalesPeople")]
	[TestCase("Salesperson", "Salespeople")]
	[TestCase("HTTPProxy", "HTTPProxies")]
	[TestCase("BillOfLading", "BillsOfLading")]
	[TestCase("OutOfStock", "OutOfStocks")]
	[TestCase("order_entry", "order_entries")]
	public void OnlyTheHeadWordChanges(string name, string plural) => Assert.That(EnglishPlural.Of(name), Is.EqualTo(plural));

	[TestCase("OrderDetails")]
	[TestCase("Settings")]
	[TestCase("People")]
	[TestCase("Criteria")]
	[TestCase("Areas")]
	[TestCase("News")]
	[TestCase("Series")]
	[TestCase("UserData")]
	[TestCase("Equipment")]
	[TestCase("SKUs")]
	[TestCase("Salesmen")]
	[TestCase("CustomerKpis")]
	[TestCase("OrderSkus")]
	[TestCase("Pdfs")]
	public void AlreadyPluralOrWithoutOne_StaysAsItIs(string name) => Assert.That(EnglishPlural.Of(name), Is.EqualTo(name));

	[TestCase("SKU", "SKUs")]
	[TestCase("OrderSMS", "OrderSMSes")]
	[TestCase("Sms", "Smses")]
	[TestCase("Category2", "Category2s")]
	[TestCase("T", "Ts")]
	public void AcronymsAndDigits(string name, string plural) => Assert.That(EnglishPlural.Of(name), Is.EqualTo(plural));
}
