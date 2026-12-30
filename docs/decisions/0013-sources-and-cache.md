# 0013. Stream originals and publish complete cache files

Status: accepted.

## Boundaries

Following 0003 and 0010, the adapter constructs one FolderImageSource per
folder, resolved against the content root. Prefix matching, duplicate
checks, strict binding and the resize queue belong to the adapter or
pipeline. Pass a decoded relative path once. IImageSource.OpenAsync returns
null for refusal or absence. Dispose ImageOriginal after sending or decoding.
A seekable stream supports ranges without a second source method. Length
and last modification time may be unknown.

Reject traversal on both operating systems, including device stems with
extensions, wildcards and reserved punctuation of Windows. The adapter applies
these rules before it asks any source. A source of the host that combines the
path with a folder is then safe on Windows, at the price of blob names with
such characters. On Windows and Linux resolve the root once at
startup, then require each final handle path to start with that resolved
directory and a separator. This permits aliases inside the same tree,
including a linked root. Reconstruct the source after retargeting the root.
On Linux inspect an O_PATH descriptor with statx before reopening that
regular file through procfs. This avoids waiting on a pipe or opening a
device. Other platforms conservatively refuse links below the root.
Keep the tree under trusted management.

## Keys and lifecycle

At startup construct DiskCache from ImageFormatterOptions.Cache, a
stable nonempty application ID, a TimeProvider and the adapter's logging callback.
The adapter implements IImageCache on top of it, because only the adapter
knows prefixes and sources. Validate on construction and probe a writable folder when
enabled. Bind sizes in bytes and durations as TimeSpan. Defaults are 1 GiB,
512 MiB reserve, one minute minimum age, no expiry and a 30 second retry
delay. A zero minimum or reserve disables that protection. Use a private
parent folder. The default one carries the account in its name, because the
temporary folder of Linux is shared: with a fixed name, the first account
would own it and an application of a second one could not start. Outside
Windows, set the mode of the default folder to 0700 whenever it is made, also
when a clean-up removed it while the application runs. Only the owner can set
the mode, except that root can for any folder. On Linux therefore compare the
owner as well, before every read, write and removal. Other systems give each
account a temporary folder of its own. Compare resolved paths to recognise the
default folder, because TMPDIR may contain doubled separators.

The application ID is the application name. The content root is not part of it,
because a deployment to a new folder would leave the old cache behind with its
own budget. Both default and configured folders receive a subdirectory named
by the SHA-256 digest of the ID. This also scopes clear operations and disk
budgets. Applications with the same name share them, and the identity of the
source keeps their originals apart.

For DiskCache.CreateKey supply the length-prefixed identity of the source and
the decoded rooted original address including the registered source prefix in
canonical spelling. The identity of a folder is its resolved path, that of a
container its address without the query. A source without one gets the content
root. Moving a prefix to other originals therefore changes all keys. Use the
same text for RemoveAsync. Preserve filename case, except in a folder on
Windows and macOS: there, use upper case, or each spelling of one file would be
stored and one removal would miss the others. Never join names of two files,
because one picture would then be served for the other. ToUpperInvariant does:
of all characters, tried with files on NTFS, it joins 436 that Windows keeps
apart, such as the micro sign and the Greek letter. RtlUpcaseUnicodeChar made
no mistake in either direction, applied to each UTF-16 unit. The rules of macOS
are not available through .NET, so join only A to Z there: a removal can then
miss a spelling, which is the lesser harm. In a directory that Windows
treats as case-sensitive, two names that differ only in case are one image.
Windows also opens a file by a generated short name. Refuse it by comparing the
end of the path with GetLongPathNameW, only for a path with a tilde. That
function has to list every folder above the file. An account that may not do so
gets the comparison with the path of the open file instead.
Prefix the address with the uppercase
hexadecimal application digest and hash the UTF-8 bytes with
SHA-256 for the directory. Hash its uppercase hex digest followed by
ImageRequest.CacheKey for the file. Bump the request key
version when encoded bytes change. Old entries then age out normally.
Bare originals bypass disk storage. Check signatures
before lookup and use a hit without consulting the source.

Each file contains the binary result digest, creation UTC ticks, format
byte, payload length, SHA-256 of the payload, SHA-256 of all fields before it,
then the encoded bytes. Integers are little endian. Verify both before returning
anything. This detects damage and misplaced entries. It assumes trusted cache writers.

The digest of the payload is the quoted ETag. An ETag made from the address
would confirm an old copy for ever, also after the original was replaced and
its results removed. A browser that asks again now costs a lookup, or a new
result when the entry is gone. An untouched original gets an ETag from its time
of change and length, and none if the source does not know the time.

Up to 256 KiB, a hit is read into memory and shared by the visitors that wait
for it. A larger one is verified in slices and sent from the open file, and each
visitor opens it separately. Visitors can take minutes to receive a picture and
the server copies each write as a whole, so also send in slices of 64 KiB.
Thirty visitors that did not read a result of 32 MB held 1.5 GB before this,
and a few MB after it. A new result of that size is stored first and then sent
from disk. A disk can hang, so wait at most a second for that and then send it
from memory.

On a miss, start sending a small result to the visitor first.
Start StoreAsync on the same buffer alongside the send or after it completes.
Await both operations before returning pooled memory. Keep the cache write
out of the path to the first response byte. A failed store leaves the
response untouched.

## Space and concurrency

Serialize mutations with an instance semaphore and an exclusive file handle
across processes. Hold it through a same-directory-tree rename. Startup
counts in the background and reclaims the single staging file under that
same lease. Readers need no lease and persist last use through the open
file's modification time. If another account owns the file, setting the time
fails and the hit is used all the same. A removal raises a version number before and after it deletes, because
a job in between can still read an entry that is about to go.
Jobs that started earlier no longer share their result with new visitors, and
the number is compared again under the lease before a result is written, so
no picture of a removed original returns. Another process does not see that
number. Each removal therefore also writes a random identifier to a file in the
folder, after it has deleted, so that a full disk has room, and before it gives
up the lease. A job reads it before it opens the original and compares it under
the lease. If the identifier cannot be written, report the failure. Removal reports files that remain,
unlike storing, where a failure is only logged. File sharing and atomic rename must work on
the chosen volume. Network filesystems can have stale metadata.

Round the entire file up to the allocation unit before admission. Obtain
it from GetDiskFreeSpaceW on the Windows drive or statvfs on Linux.
If unavailable, assume 4096 bytes. Use ordinary uncompressed volumes with a single allocation unit under the
root. Directory metadata, filesystem journals, delayed release of unlinked
files and compression are outside this model. Reserve room for the entire
replacement while the old file still exists. Keep a running total and
rescan on pressure or when another process has written. Each writer has a
random identifier and leaves it in the lease file for this. Write it only when
the file holds another: a virus scanner opens a file after each change, and the
next store then finds the lease in use. A modification time would need
the owner of that file and can coincide. Windows does not replace a file that a
visitor still receives, but it gives up its name at once when it is deleted, so
delete it first when a replacement is refused. A network folder keeps the name
until the last visitor has the file, and other results are stored meanwhile. Select oldest eligible files in bounded
batches, rescanning for the next batch when needed. This trades scan work
under pressure for bounded memory even after reducing a limit. Minimum age
uses creation time. If last use already exceeds the minimum age, skip
the header read. Rate-limit storage errors to one report per retry period.
A hit never puts last use before creation. When creation is in the future,
use elapsed time since startup or the latest observed clock rollback as
a conservative age. Cap future last-use times at the scan time for ordering.
Use monotonic timestamps for retry and reporting intervals. Waiting for
the writer lease yields the thread. After failure, queued writers skip
their attempt even if the retry interval has already passed.
Expiry is independent of access. Explicit removal ignores both ages.

## Checks

For application ID `one`, original `/a` and request key `v1:1`, three independent Get-FileHash
invocations over UTF-8 streams yielded
`1176F24FB8297D3A8B96EE092472607F6B1C7ECB22A9BBA8C4C6AE94E9F3C1CB`.
StorageTests checks all 64 hex digits. The crash test stops a child test
process after flushing the header and before writing the payload. A write
hook simulates exhaustion even when the filesystem reports sufficient space.

## Operating system checks

The source register lists the API contracts. Linux headers on x86-64 gave
O_PATH 0x200000, O_CLOEXEC 0x80000, AT_EMPTY_PATH 0x1000, STATX_TYPE 1,
S_IFMT 0xf000 and S_IFREG 0x8000. The statx layout places stx_mode at
byte 28 and stx_uid at byte 20. STATX_UID is 8, AT_FDCWD -100 and
AT_SYMLINK_NOFOLLOW 0x100. The second unsigned long in statvfs gives the fragment size.
Microsoft Learn specifies FILE_FLAG_BACKUP_SEMANTICS 0x02000000,
FILE_TYPE_DISK 1 and zero for FILE_NAME_NORMALIZED and VOLUME_NAME_DOS.

A separate program used existing files with distinct contents as controls.

- Windows and Linux refused 20 parent-path variations each, including mixed
  separators, empty segments, trailing spaces and dots, escaped text,
  repeated escaping, Unicode lookalikes and a null character.
- Windows refused an extended absolute path to the outside file.
- Windows refused a UNC path to the same file before network access.
- Windows refused an existing named alternate data stream and the explicit default stream.
- A Windows short directory name returned the expected original.
- A temporary substituted drive returned the expected original.
- Across 32 junction changes between inside and outside, 623 reads returned
  the inside byte and 9,397 missed. None returned outside bytes or threw.
- A source rooted on a second Windows volume returned the expected original.
- Linux refused a FIFO without a writer and a character device.
- A 5 MiB write to a 4 MiB tmpfs with optimistic free-space reporting
  reached ENOSPC. The cache logged it, removed staging and stored 1 KiB next.
- An unprivileged Linux process changed a writable cache directory to mode
  0555. The cache logged denial, returned a miss and stored again after
  permission was restored.
