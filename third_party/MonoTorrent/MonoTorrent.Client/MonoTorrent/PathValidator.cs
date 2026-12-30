//
// PathValidator.cs
//
// Authors:
//   Alan McGovern alan.mcgovern@gmail.com
//
// Copyright (C) 2020 Alan McGovern
//
// Permission is hereby granted, free of charge, to any person obtaining
// a copy of this software and associated documentation files (the
// "Software"), to deal in the Software without restriction, including
// without limitation the rights to use, copy, modify, merge, publish,
// distribute, sublicense, and/or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to
// the following conditions:
// 
// The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
// LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
// OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
// WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
//


using System;
using System.IO;

namespace MonoTorrent
{
    static class PathValidator
    {
        /// <summary>
        /// Makes sure a path from a torrent is relative and stays below the folder it is used in. The rules are the same on
        /// every system: both separators count wherever they appear, because Windows treats them alike.
        /// </summary>
        public static void Validate (string path)
        {
            // A drive letter makes a path absolute on Windows.
            if (path.Length > 1 && path[1] == ':')
                throw new ArgumentException ($"The path '{path}' cannot be an absolute path.");

            // An empty first part means the path starts with a separator. Windows ignores trailing dots and
            // spaces, so a part made of nothing else is either '.', '..' or no name at all.
            foreach (var part in path.Split ('/', '\\'))
                if (part.TrimEnd (' ', '.').Length == 0)
                    throw new ArgumentException ($"The path '{path}' must stay inside the folder of the torrent.");
        }

        /// <summary>
        /// Joins a path from a torrent to the folder it belongs in, and fails if the result is outside of that folder.
        /// </summary>
        public static string Combine (string folder, string path)
        {
            var root = Path.GetFullPath (folder);
            if (!Path.EndsInDirectorySeparator (root))
                root += Path.DirectorySeparatorChar;
            var combined = Path.GetFullPath (Path.Combine (root, path));
            if (combined.Length == root.Length || !combined.StartsWith (root, StringComparison.Ordinal))
                throw new ArgumentException ($"The path '{path}' must stay inside the folder of the torrent.");
            return combined;
        }
    }
}
