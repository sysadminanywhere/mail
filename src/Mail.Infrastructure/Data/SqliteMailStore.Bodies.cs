using System.Globalization;
using System.Text.Json;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Mail;
using Microsoft.Data.Sqlite;

namespace Mail.Infrastructure.Data;

public sealed partial class SqliteMailStore
{
    public async Task<MessageBody?> GetBodyAsync(long messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MessageId, Html, Text, AttachmentsJson, AttachmentsLoaded, ReplyInfoJson, InlineImagesLoaded,
                   ContentVersion
            FROM Bodies WHERE MessageId = $id;
            """;
        command.Parameters.AddWithValue("$id", messageId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var attachments = new List<MailAttachment>();
        if (!reader.IsDBNull(3))
        {
            try
            {
                attachments = JsonSerializer.Deserialize<List<MailAttachment>>(reader.GetString(3)) ?? [];
            }
            catch (JsonException)
            {
                attachments = [];
            }
        }

        return new MessageBody
        {
            MessageId = reader.GetInt64(0),
            Html = reader.IsDBNull(1) ? null : reader.GetString(1),
            Text = reader.IsDBNull(2) ? null : reader.GetString(2),
            Attachments = attachments,
            AttachmentsLoaded = !reader.IsDBNull(4) && reader.GetInt32(4) != 0,
            ReplyInfo = ReadReplyInfo(reader),
            InlineImagesLoaded = reader.GetInt32(6) != 0,
            ContentVersion = reader.GetInt32(7),
        };
    }

    private static MailReplyInfo? ReadReplyInfo(SqliteDataReader reader)
    {
        try
        {
            return reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<MailReplyInfo>(reader.GetString(5));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task SaveBodyAsync(MessageBody body, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Bodies (MessageId, Html, Text, AttachmentsJson, AttachmentsLoaded, ReplyInfoJson,
                                InlineImagesLoaded, ContentVersion)
            VALUES ($id, $html, $text, $attachments, $loaded, $replyInfo, $inlineImagesLoaded, $contentVersion)
            ON CONFLICT(MessageId) DO UPDATE SET
                Html = excluded.Html,
                Text = excluded.Text,
                AttachmentsJson = excluded.AttachmentsJson,
                AttachmentsLoaded = excluded.AttachmentsLoaded,
                ReplyInfoJson = excluded.ReplyInfoJson,
                InlineImagesLoaded = excluded.InlineImagesLoaded,
                ContentVersion = excluded.ContentVersion;
            """;
        command.Parameters.AddWithValue("$id", body.MessageId);
        command.Parameters.AddWithValue("$html", (object?)body.Html ?? DBNull.Value);
        command.Parameters.AddWithValue("$text", (object?)body.Text ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$attachments",
            body.Attachments.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(body.Attachments));
        command.Parameters.AddWithValue("$loaded", body.AttachmentsLoaded ? 1 : 0);
        command.Parameters.AddWithValue("$replyInfo",
            body.ReplyInfo is null ? DBNull.Value : JsonSerializer.Serialize(body.ReplyInfo));
        command.Parameters.AddWithValue("$inlineImagesLoaded", body.InlineImagesLoaded ? 1 : 0);
        command.Parameters.AddWithValue("$contentVersion", body.ContentVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);

        if (body.AttachmentsLoaded)
        {
            var hasFileAttachments = body.Attachments.Any(attachment => !attachment.IsInline);
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Messages SET HasAttachments = $has WHERE Id = $id;";
            update.Parameters.AddWithValue("$has", hasFileAttachments ? 1 : 0);
            update.Parameters.AddWithValue("$id", body.MessageId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<long> GetCachedBodySizeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(
                COALESCE(LENGTH(CAST(Html AS BLOB)), 0) +
                COALESCE(LENGTH(CAST(Text AS BLOB)), 0) +
                COALESCE(LENGTH(CAST(AttachmentsJson AS BLOB)), 0) +
                COALESCE(LENGTH(CAST(ReplyInfoJson AS BLOB)), 0)), 0)
            FROM Bodies;
            """;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    public async Task ClearCachedBodiesAsync(CancellationToken cancellationToken = default)
    {
        await using (var connection = await OpenAsync(cancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Bodies;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException)
        {
            // The cached content is gone even if the database cannot be compacted immediately.
        }
    }
}
