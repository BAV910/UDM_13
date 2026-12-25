using System.Collections.Generic;

namespace Shared.Messages
{
	public class Message
	{
		public string Type { get; set; } = "";
		public string FileName { get; set; } = "";
		public long Offset { get; set; }
		public long FileSize { get; set; }
		public int ChunkSize { get; set; }
		public string Data { get; set; } = "";
		public string Sha256 { get; set; } = "";
		public string Error { get; set; } = "";
		public List<string> Files { get; set; } = new List<string>();
		public bool Success { get; set; }
	}
}