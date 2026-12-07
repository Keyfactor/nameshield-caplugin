using Newtonsoft.Json;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Keyfactor.Extensions.CAPlugin.Nameshield.Models
{
	public class ErrorData
	{
		[JsonPropertyName("errors")]
		[JsonProperty("errors")]
		public List<Error> Errors { get; set; }
	}
	public class Error
	{
		[JsonPropertyName("status")]
		[JsonProperty("status")]
		public string Status { get; set; }
		[JsonPropertyName("title")]
		[JsonProperty("title")]
		public string Title { get; set; }
		// The Nameshield OpenAPI spec names this field "details" (plural).
		[JsonPropertyName("details")]
		[JsonProperty("details")]
		public string Detail { get; set; }

		// Tolerate the singular "detail" (standard JSON:API) in case some endpoints use it.
		[JsonPropertyName("detail")]
		[JsonProperty("detail")]
		private string DetailSingular
		{
			set { Detail ??= value; }
		}
	}
}
