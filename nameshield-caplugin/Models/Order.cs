using Newtonsoft.Json;

using Org.BouncyCastle.Tls;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Keyfactor.Extensions.CAPlugin.Nameshield.Models
{
	public class OrderData
	{
		[JsonPropertyName("data")]
		[JsonProperty("data")]
		public Order Order { get; set; }
	}

	public class OrdersData
	{
		[JsonPropertyName("data")]
		[JsonProperty("data")]
		public List<Order> Orders { get; set; }

		[JsonPropertyName("links")]
		[JsonProperty("links")]
		public LinkData Links { get; set; }
	}

	public class Order
	{
		[JsonPropertyName("id")]
		[JsonProperty("id")]
		public string Id { get; set; }
		[JsonPropertyName("attributes")]
		[JsonProperty("attributes")]
		public OrderAttributes Attributes { get; set; }
		[JsonPropertyName("relationships")]
		[JsonProperty("relationships")]
		public OrderRelationships Relationships { get; set; }
	}

	public class OrderAttributes
	{
		[JsonPropertyName("status")]
		[JsonProperty("status")]
		public string Status { get; set; }
		[JsonPropertyName("can_renew_at")]
		[JsonProperty("can_renew_at")]
		public string CanRenewAt { get; set; }
		[JsonPropertyName("action")]
		[JsonProperty("action")]
		public string Action { get; set; }
		[JsonPropertyName("created_at")]
		[JsonProperty("created_at")]
		public string CreatedAt { get; set; }
		[JsonPropertyName("updated_at")]
		[JsonProperty("updated_at")]
		public string UpdatedAt { get; set; }
		// Only returned when requested with fields[order]=pem; the PEM issued by this specific order.
		[JsonPropertyName("pem")]
		[JsonProperty("pem")]
		public string Pem { get; set; }
	}

	public class OrderRelationships
	{
		[JsonPropertyName("certificate")]
		[JsonProperty("certificate")]
		public OrderCertRelationship Certificate { get; set; }
		[JsonPropertyName("product")]
		[JsonProperty("product")]
		public OrderCertRelationship Product { get; set; }
	}

	public class OrderCertRelationship
	{
		[JsonPropertyName("data")]
		[JsonProperty("data")]
		public RelationshipData Data { get; set; }
	}
}
