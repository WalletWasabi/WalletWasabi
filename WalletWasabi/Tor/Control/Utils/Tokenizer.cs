using System.Text;
using WalletWasabi.Tor.Control.Exceptions;

namespace WalletWasabi.Tor.Control.Utils;

/// <summary>
/// Helper functions for parsing Tor control protocol replies.
/// </summary>
/// <seealso href="https://github.com/torproject/torspec/blob/main/control-spec.txt">See 2.3. Replies from Tor to the controller</seealso>
public static class Tokenizer
{
	/// <summary>
	/// Splits input string using space separator (" ") into at most two parts - token and remainder.
	/// </summary>
	public static (string token, string remainder) ReadUntilSeparator(string input)
	{
		if (input == "")
		{
			throw new TorControlReplyParseException("Expected a token.");
		}

		var parts = input.Split(separator: ' ', count: 2);

		if (parts.Length == 2)
		{
			return (parts[0], parts[1]);
		}
		else
		{
			return (parts[0], "");
		}
	}

	/// <summary>
	/// Reads <c>&lt;KEY&gt;=&lt;VALUE&gt;</c>.
	/// </summary>
	/// <param name="allowValueAsQuotedString">If <c>true</c>, reads <c>&lt;KEY&gt;=QuotedString</c>.</param>
	public static (string key, string value, string remainder) ReadKeyValueAssignment(string input, bool allowValueAsQuotedString = false)
	{
		int valueStartAt = input.IndexOf('=');

		if (valueStartAt == -1)
		{
			throw new TorControlReplyParseException("Missing equal sign ('=').");
		}

		var key = input[0..valueStartAt];
		var remainder = input[(valueStartAt + 1)..];
		string value;

		if (remainder.Length == 0)
		{
			value = "";
		}
		else if (allowValueAsQuotedString && remainder.Length > 0 && remainder[0] == '"')
		{
			(value, remainder) = ReadQuotedString(remainder);
			remainder = remainder.TrimStart(' ');
		}
		else
		{
			(value, remainder) = ReadUntilSeparator(remainder);
		}

		return (key, value, remainder);
	}

	/// <summary>
	/// Reads <c>&lt;KEY&gt;=QuotedString</c> string from <paramref name="input"/>.
	/// </summary>
	/// <returns>Quoted string content.</returns>
	public static (string value, string remainder) ReadKeyQuotedValueAssignment(string key, string input)
	{
		input = ReadExactString(key, input);
		input = ReadExactString("=", input);
		(string value, string remainder) = ReadQuotedString(input);

		if (remainder != "")
		{
			remainder = remainder[1..];
		}

		return (value, remainder);
	}

	public static (string value, string remainder) ReadQuotedString(string input)
	{
		int startAt = input.IndexOf('"');

		if (startAt != 0)
		{
			throw new TorControlReplyParseException("Quote character must be the first character in the input.");
		}

		if (input.Length == 1)
		{
			throw new TorControlReplyParseException("Unexpected end of string.");
		}

		var value = new StringBuilder();

		for (int i = 1; i < input.Length; i++)
		{
			char c = input[i];

			if (c == '"')
			{
				return (value.ToString(), input[(i + 1)..]);
			}

			if (c == '\\' && i + 1 < input.Length)
			{
				char next = input[++i];

				if (next is not ('\\' or '"'))
				{
					value.Append(c);
				}

				value.Append(next);
				continue;
			}

			value.Append(c);
		}

		throw new TorControlReplyParseException("Missing closing quote character.");
	}

	/// <summary>
	/// Makes sure that <paramref name="input"/> starts with <paramref name="expectedStart"/>.
	/// </summary>
	public static string ReadExactString(string expectedStart, string input)
	{
		if (!input.StartsWith(expectedStart, StringComparison.Ordinal))
		{
			throw new TorControlReplyParseException($"Expected input to start with '{expectedStart}'.");
		}

		return input[expectedStart.Length..];
	}

	/// <summary>Parses a string value to an enum value.</summary>
	/// <remarks>Tor spec mandates (in general) that unknown values cannot lead to crash of a Tor control parser.</remarks>
	public static T ParseEnumValue<T>(string value, T defaultValue) where T : struct
	{
		if (!Enum.TryParse(value, out T result))
		{
			result = defaultValue;
		}

		return result;
	}
}
