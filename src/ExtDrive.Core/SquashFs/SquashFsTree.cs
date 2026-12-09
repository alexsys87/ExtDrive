using System.Text;
using ExtDrive.Core.FileSystems;

namespace ExtDrive.Core.SquashFs;

/// <summary>Inode of a tree to be written as SquashFS. Several nodes may share one inode (hard links).</summary>
public sealed class SquashTreeInode
{
    public FsEntryType Type { get; init; }

    /// <summary>Permission bits (including setuid/setgid/sticky); the type bits are ignored.</summary>
    public uint Mode { get; set; }

    public uint Uid { get; set; }
    public uint Gid { get; set; }

    /// <summary>Modification time, Unix seconds.</summary>
    public long MTime { get; set; }

    /// <summary>File size; must match what <see cref="OpenData"/> returns.</summary>
    public long Size { get; set; }

    /// <summary>Opens the file content for reading (files only).</summary>
    public Func<Stream>? OpenData { get; set; }

    public string? LinkTarget { get; set; }

    /// <summary>Raw Linux device number (rdev) of a device node.</summary>
    public uint Device { get; set; }

    public IReadOnlyList<KeyValuePair<string, byte[]>>? Xattrs { get; set; }
}

/// <summary>Name in a tree to be written as SquashFS.</summary>
public sealed class SquashTreeNode
{
    private readonly List<SquashTreeNode> _children = [];

    public SquashTreeNode(string name, SquashTreeInode inode)
    {
        Name = name;
        Inode = inode;
    }

    public string Name { get; }
    public SquashTreeInode Inode { get; }
    public SquashTreeNode? Parent { get; private set; }
    public IReadOnlyList<SquashTreeNode> Children => _children;
    public bool IsDirectory => Inode.Type == FsEntryType.Directory;

    public string Path => Parent is null ? "/" : FsPath.Combine(Parent.Path, Name);

    public SquashTreeNode Add(SquashTreeNode child)
    {
        if (!IsDirectory)
        {
            throw new InvalidOperationException($"{Path} is not a directory.");
        }

        if (child.Parent is not null)
        {
            throw new InvalidOperationException($"{child.Name} already has a parent.");
        }

        if (child.Name.Length == 0 || child.Name is "." or ".." || child.Name.Contains('/') || Encoding.UTF8.GetByteCount(child.Name) > 256)
        {
            throw new FsException(FsError.InvalidName, $"Invalid SquashFS file name '{child.Name}'.");
        }

        child.Parent = this;
        _children.Add(child);
        return child;
    }

    /// <summary>All nodes, the root first, depth first.</summary>
    public IEnumerable<SquashTreeNode> Walk()
    {
        var stack = new Stack<SquashTreeNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            for (int i = n._children.Count - 1; i >= 0; i--)
            {
                stack.Push(n._children[i]);
            }
        }
    }
}
