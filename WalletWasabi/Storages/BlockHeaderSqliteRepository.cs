using Microsoft.Data.Sqlite;
using System.Diagnostics.CodeAnalysis;
using WalletWasabi.Blockchain.Blocks;

namespace WalletWasabi.Storages;

/// <summary>
/// SQLite-based storage for block headers.
/// </summary>
/// <remarks>The implementation is thread-safe because <see cref="SqliteConnection"/> are created per operation. The connection pool is used for efficiency.</remarks>
public class BlockHeaderSqliteRepository
{
	private readonly Network _network;
	private readonly SqliteConnectionFactory _connectionFactory;

	public BlockHeaderSqliteRepository(Network network, SqliteConnectionFactory connectionFactory)
	{
		_network = network;
		_connectionFactory = connectionFactory;
	}

	/// <summary>
	/// Creates and opens a new pooled connection.
	/// </summary>
	public SqliteConnection CreateConnection()
		=> _connectionFactory();

	/// <summary>
	/// Returns all block headers with height ≥ than the given one.
	/// </summary>
	/// <param name="limit">If a maximum number is specified, the number of returned records is limited to this value.</param>
	public ImmutableArray<BlockHeaderAndHeight> FetchAll(uint fromHeight, int limit = -1)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();

		command.CommandText = "SELECT * FROM block_header WHERE block_height >= $block_height ORDER BY block_height LIMIT $limit";
		command.Parameters.AddWithValue("$block_height", fromHeight);
		command.Parameters.AddWithValue("$limit", limit);

		using var reader = command.ExecuteReader();

		var result = ImmutableArray.CreateBuilder<BlockHeaderAndHeight>();

		while (reader.Read())
		{
			var item = ReadRow(reader);
			result.Add(item);
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Tries to get the block header with the lowest height from the database table (i.e. a checkpoint).
	/// </summary>
	public bool TryGetFirst([NotNullWhen(true)] out BlockHeaderAndHeight? result)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT * FROM block_header ORDER BY block_height ASC LIMIT 1";

		using var reader = command.ExecuteReader();

		if (!reader.Read())
		{
			result = null;
			return false;
		}

		// Stored block headers are considered to be valid.
		result = ReadRow(reader);
		return true;
	}

	/// <summary>
	/// Tries to get the block header with the highest height from the database table.
	/// </summary>
	public bool TryGetLast([NotNullWhen(true)] out BlockHeaderAndHeight? result)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT * FROM block_header ORDER BY block_height DESC LIMIT 1";

		using var reader = command.ExecuteReader();

		if (!reader.Read())
		{
			result = null;
			return false;
		}

		// Stored block headers are considered to be valid.
		result = ReadRow(reader);
		return true;
	}

	/// <summary>
	/// Removes the block header with the highest height from the database table.
	/// </summary>
	public bool TryRemoveLast([NotNullWhen(true)] out BlockHeaderAndHeight? header)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "DELETE FROM block_header WHERE block_height = (SELECT MAX(block_height) FROM block_header) returning *";

		using var reader = command.ExecuteReader();

		if (!reader.Read())
		{
			header = null;
			return false;
		}

		// Stored block headers are considered to be valid.
		header = ReadRow(reader);
		return true;
	}	

	private BlockHeaderAndHeight ReadRow(SqliteDataReader reader)
	{
		var height = (uint)reader.GetInt64(0);

		var header = _network.Consensus.ConsensusFactory.CreateBlockHeader();
		header.Version = reader.GetInt32(2);
		header.HashPrevBlock = new uint256((byte[])reader["prev_block_hash"]);
		header.HashMerkleRoot = new uint256((byte[])reader["merkle_root"]);
		header.BlockTime = Utils.UnixTimeToDateTime((uint)reader.GetInt64(5));
		header.Bits = new Target((uint)reader.GetInt64(6));
		header.Nonce = (uint)reader.GetInt64(7);

		var blockHash = new uint256((byte[])reader["block_hash"]);

		if (blockHash != header.GetHash())
		{
			throw new InvalidOperationException("Invalid block hash detected.");
		}


		return new BlockHeaderAndHeight(height, header);
	}

	/// <summary>
	/// Append a new block header along with its blockchain height to the table.
	/// </summary>
	/// <returns><c>true</c> if a row was appended, <c>false</c> otherwise (even in case of an error).</returns>
	public bool TryAppend(BlockHeader header, uint height)
	{
		try
		{
			using var connection = _connectionFactory();
			return TryAppend(connection, header, height);
		}
		catch (SqliteException)
		{
			return false;
		}
	}

	public bool TryAppend(SqliteConnection connection, BlockHeader header, uint height)
	{
		try
		{
			using var insertCommand = connection.CreateCommand();
			insertCommand.CommandText = """
				INSERT INTO block_header (block_height, block_hash, version, prev_block_hash, merkle_root, epoch_block_time, bits, nonce)
				VALUES ($block_height, $block_hash, $version, $prev_block_hash, $merkle_root, $block_time, $bits, $nonce)
				""";

			insertCommand.Parameters.AddWithValue("$block_height", height);
			insertCommand.Parameters.AddWithValue("$block_hash", header.GetHash().ToBytes());
			insertCommand.Parameters.AddWithValue("$version", header.Version);
			insertCommand.Parameters.AddWithValue("$prev_block_hash", header.HashPrevBlock.ToBytes());
			insertCommand.Parameters.AddWithValue("$merkle_root", header.HashMerkleRoot.ToBytes());
			insertCommand.Parameters.AddWithValue("$block_time", (long)Utils.DateTimeToUnixTime(header.BlockTime));
			insertCommand.Parameters.AddWithValue("$bits", (long)(uint)header.Bits);
			insertCommand.Parameters.AddWithValue("$nonce", (long)header.Nonce);

			return insertCommand.ExecuteNonQuery() > 0;
		}
		catch (SqliteException)
		{
			return false;
		}
	}

	/// <summary>
	/// Inserts many block headers atomically, in a single transaction, using one prepared command.
	/// </summary>
	/// <returns>Number of inserted rows, or <c>-1</c> on failure.</returns>
	public bool TryAppendMany(IEnumerable<ChainedBlock> blocks, out int count)
	{
		var insertedRows = 0;

		try
		{
			using var connection = _connectionFactory();
			using var transaction = connection.BeginTransaction();

			using var command = connection.CreateCommand();
			command.CommandText = """
				INSERT INTO block_header (block_height, block_hash, version, prev_block_hash, merkle_root, epoch_block_time, bits, nonce)
				VALUES ($block_height, $block_hash, $version, $prev_block_hash, $merkle_root, $block_time, $bits, $nonce)
				""";

			var pHeight = command.Parameters.Add("$block_height", SqliteType.Integer);
			var pHash = command.Parameters.Add("$block_hash", SqliteType.Blob);
			var pVersion = command.Parameters.Add("$version", SqliteType.Integer);
			var pPrev = command.Parameters.Add("$prev_block_hash", SqliteType.Blob);
			var pMerkle = command.Parameters.Add("$merkle_root", SqliteType.Blob);
			var pTime = command.Parameters.Add("$block_time", SqliteType.Integer);
			var pBits = command.Parameters.Add("$bits", SqliteType.Integer);
			var pNonce = command.Parameters.Add("$nonce", SqliteType.Integer);

			command.Prepare();

			foreach (var block in blocks)
			{
				var header = block.Header;

				pHeight.Value = (long)block.Height;
				pHash.Value = block.HashBlock.ToBytes();
				pVersion.Value = (long)header.Version;
				pPrev.Value = header.HashPrevBlock.ToBytes();
				pMerkle.Value = header.HashMerkleRoot.ToBytes();
				pTime.Value = (long)Utils.DateTimeToUnixTime(header.BlockTime);
				pBits.Value = (long)(uint)header.Bits;
				pNonce.Value = (long)header.Nonce;

				insertedRows += command.ExecuteNonQuery();
			}

			transaction.Commit();
			count = insertedRows;

			return true;
		}
		catch (SqliteException ex)
		{
			Logger.LogError("Failed to save block headers.", ex);
			count = insertedRows;
			return false;
		}
	}

	/// <summary>
	/// Clears the table.
	/// </summary>
	/// <returns><c>true</c> if at least one row was deleted, <c>false</c> otherwise.</returns>
	public bool Clear()
	{
		using var connection = _connectionFactory();
		using var createCommand = connection.CreateCommand();
		createCommand.CommandText = "DELETE FROM block_header";
		int affectedLines = createCommand.ExecuteNonQuery();

		return affectedLines > 0;
	}
}
