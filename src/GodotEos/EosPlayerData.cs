using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Epic.OnlineServices;
using Epic.OnlineServices.PlayerDataStorage;

namespace GodotEos;

/// <summary>
/// The signed-in player's own files in the service's Player Data Storage: read, write, list and delete by name. The
/// service encrypts them with the product's encryption key (<see cref="EosKeys.EncryptionKey"/>, required) and throttles
/// writes, so a game should save on checkpoints, not on every change.
/// </summary>
public sealed class EosPlayerData
{
    private const uint Chunk = 64 * 1024;

    private readonly EosPlatform _platform;

    public EosPlayerData(EosPlatform platform)
    {
        _platform = platform;
    }

    /// <summary>The file's contents; null when the player has no file by that name.</summary>
    public Task<byte[]?> ReadAsync(string name) =>
        _platform.Run<byte[]?>((platform, done) =>
        {
            if (_platform.User is not { } user)
            {
                done.TrySetException(new InvalidOperationException("sign in first"));
                return;
            }
            var data = new MemoryStream();
            var read = new ReadFileOptions
            {
                LocalUserId = user,
                Filename = name,
                ReadChunkLengthBytes = Chunk,
                ReadFileDataCallback = (ref ReadFileDataCallbackInfo chunk) =>
                {
                    if (chunk.DataChunk.Array is { } array)
                        data.Write(array, chunk.DataChunk.Offset, chunk.DataChunk.Count);
                    return ReadResult.ContinueReading;
                },
            };
            PlayerDataStorageFileTransferRequest? request = null;
            request = platform.GetPlayerDataStorageInterface().ReadFile(ref read, null, (ref ReadFileCallbackInfo info) =>
            {
                if (info.ResultCode == Result.Success)
                    done.TrySetResult(data.ToArray());
                else if (info.ResultCode == Result.NotFound)
                    done.TrySetResult(null);
                else
                    EosPlatform.Fail(done, $"reading '{name}'", info.ResultCode);
                request?.Release();
            });
        });

    /// <summary>Writes the whole file, replacing it.</summary>
    public Task WriteAsync(string name, byte[] data) =>
        _platform.Run<bool>((platform, done) =>
        {
            if (_platform.User is not { } user)
            {
                done.TrySetException(new InvalidOperationException("sign in first"));
                return;
            }
            int sent = 0;
            var write = new WriteFileOptions
            {
                LocalUserId = user,
                Filename = name,
                ChunkLengthBytes = Chunk,
                WriteFileDataCallback = (ref WriteFileDataCallbackInfo chunk, out ArraySegment<byte> buffer) =>
                {
                    int count = Math.Min((int)chunk.DataBufferLengthBytes, data.Length - sent);
                    buffer = new ArraySegment<byte>(data, sent, count);
                    sent += count;
                    return sent >= data.Length ? WriteResult.CompleteRequest : WriteResult.ContinueWriting;
                },
            };
            PlayerDataStorageFileTransferRequest? request = null;
            request = platform.GetPlayerDataStorageInterface().WriteFile(ref write, null, (ref WriteFileCallbackInfo info) =>
            {
                if (info.ResultCode == Result.Success)
                    done.TrySetResult(true);
                else
                    EosPlatform.Fail(done, $"saving '{name}'", info.ResultCode);
                request?.Release();
            });
        });

    /// <summary>The names of the player's files.</summary>
    public Task<IReadOnlyList<string>> ListAsync() =>
        _platform.Run<IReadOnlyList<string>>((platform, done) =>
        {
            if (_platform.User is not { } user)
            {
                done.TrySetException(new InvalidOperationException("sign in first"));
                return;
            }
            var storage = platform.GetPlayerDataStorageInterface();
            var query = new QueryFileListOptions { LocalUserId = user };
            storage.QueryFileList(ref query, null, (ref QueryFileListCallbackInfo info) =>
            {
                if (info.ResultCode != Result.Success)
                {
                    EosPlatform.Fail(done, "listing files", info.ResultCode);
                    return;
                }
                var names = new List<string>();
                for (uint i = 0; i < info.FileCount; i++)
                {
                    var copy = new CopyFileMetadataAtIndexOptions { LocalUserId = user, Index = i };
                    if (storage.CopyFileMetadataAtIndex(ref copy, out var metadata) == Result.Success && metadata?.Filename?.ToString() is { } fileName)
                        names.Add(fileName);
                }
                done.TrySetResult(names);
            });
        });

    /// <summary>Deletes the file; false when there was none.</summary>
    public Task<bool> DeleteAsync(string name) =>
        _platform.Run<bool>((platform, done) =>
        {
            if (_platform.User is not { } user)
            {
                done.TrySetException(new InvalidOperationException("sign in first"));
                return;
            }
            var delete = new DeleteFileOptions { LocalUserId = user, Filename = name };
            platform.GetPlayerDataStorageInterface().DeleteFile(ref delete, null, (ref DeleteFileCallbackInfo info) =>
            {
                if (info.ResultCode == Result.Success)
                    done.TrySetResult(true);
                else if (info.ResultCode == Result.NotFound)
                    done.TrySetResult(false);
                else
                    EosPlatform.Fail(done, $"deleting '{name}'", info.ResultCode);
            });
        });
}
