//! The file tree and Windows path helpers that Vortex's Cyberpunk extension (V2077) works on, ported so the
//! layouts below behave the same, quirks included.
//!
//! V2077 keeps archive paths as Windows relative paths (`\` separators, directories with a trailing `\`) in a
//! `key-tree`: every file is stored under the node of its parent directory, and files at the top of the archive
//! sit under a `.` node, because `path.dirname("file")` is `.`. Node keys compare case-sensitively; the `path_eq`
//! style helpers compare case-insensitively, as V2077's do.

pub const SEP: char = '\\';
pub const ROOT: &str = "";
pub const TOPLEVEL: &str = ".";

/// Node's `path.win32.normalize` for the relative paths found in mod archives.
pub fn normalize(p: &str) -> String {
    let p = p.replace('/', "\\");
    let trailing = p.ends_with(SEP);
    let mut parts: Vec<&str> = Vec::new();
    for segment in p.split(SEP) {
        match segment {
            "" | "." => {}
            ".." => {
                if matches!(parts.last(), Some(last) if *last != "..") {
                    parts.pop();
                } else {
                    parts.push("..");
                }
            }
            other => parts.push(other),
        }
    }
    if parts.is_empty() {
        return if trailing {
            ".\\".to_string()
        } else {
            ".".to_string()
        };
    }
    let mut joined = parts.join("\\");
    if trailing {
        joined.push(SEP);
    }
    joined
}

/// Node's `path.win32.join`.
pub fn join(parts: &[&str]) -> String {
    let joined: Vec<&str> = parts.iter().copied().filter(|p| !p.is_empty()).collect();
    if joined.is_empty() {
        return ".".to_string();
    }
    normalize(&joined.join("\\"))
}

fn trim_trailing_seps(p: &str) -> &str {
    let trimmed = p.trim_end_matches(SEP);
    if trimmed.is_empty() && !p.is_empty() {
        &p[..1]
    } else {
        trimmed
    }
}

/// Node's `path.win32.dirname` for relative paths.
pub fn dirname(p: &str) -> String {
    let p = trim_trailing_seps(p);
    match p.rfind(SEP) {
        Some(0) => "\\".to_string(),
        Some(i) => p[..i].to_string(),
        None => ".".to_string(),
    }
}

/// Node's `path.win32.basename`.
pub fn basename(p: &str) -> String {
    let p = trim_trailing_seps(p);
    match p.rfind(SEP) {
        Some(i) => p[i + 1..].to_string(),
        None => p.to_string(),
    }
}

/// Node's `path.win32.extname`: from the last `.` of the file name, unless the name starts with it.
pub fn extname(p: &str) -> String {
    let base = basename(p);
    match base.rfind('.') {
        Some(0) | None => String::new(),
        Some(i) => base[i..].to_string(),
    }
}

/// V2077's `safeNormalizePath`: normalized and lower-cased.
pub fn safe_normalize(p: &str) -> String {
    normalize(p).to_lowercase()
}

pub fn path_eq(a: &str, b: &str) -> bool {
    safe_normalize(a) == safe_normalize(b)
}

pub fn path_in(paths: &[&str], p: &str) -> bool {
    paths.iter().any(|x| path_eq(x, p))
}

pub fn path_starts_with(prefix: &str, p: &str) -> bool {
    safe_normalize(p).starts_with(&safe_normalize(prefix))
}

pub fn strip_trailing_separator(p: &str) -> &str {
    p.strip_suffix(SEP).unwrap_or(p)
}

/// V2077's `normalizeDir`: the root is the `.` node, other directories lose their trailing separator.
pub fn normalize_dir(dir: &str) -> String {
    if dir == ROOT {
        TOPLEVEL.to_string()
    } else {
        strip_trailing_separator(dir).to_string()
    }
}

/// V2077's `moveFromTo`: the first occurrence of `from` in the normalized path is replaced with `to`.
pub fn move_from_to(from: &str, to: &str, file: &str) -> (String, String) {
    if from == ROOT {
        return (file.to_string(), join(&[to, file]));
    }
    let normalized = normalize(file);
    let destination = normalized.replacen(&normalize(from), &normalize(to), 1);
    (file.to_string(), destination)
}

struct Node {
    key: String,
    parent: Option<usize>,
    children: Vec<usize>,
    values: Vec<String>,
}

pub struct FileTree {
    nodes: Vec<Node>,
    inserted: Vec<String>,
    original: Vec<String>,
}

impl FileTree {
    /// V2077's `fileTreeFromPaths`: directories (paths ending in `\`) are remembered but not inserted.
    pub fn from_paths(paths: &[String]) -> FileTree {
        let mut tree = FileTree {
            nodes: vec![Node {
                key: String::new(),
                parent: None,
                children: Vec::new(),
                values: Vec::new(),
            }],
            inserted: Vec::new(),
            original: paths.to_vec(),
        };
        for path in paths.iter().filter(|p| !p.ends_with(SEP)) {
            tree.add(&dirname(path), path);
            tree.inserted.push(path.clone());
        }
        tree
    }

    fn add(&mut self, key: &str, value: &str) {
        let mut current = 0;
        if key.is_empty() {
            self.nodes[0].values.push(value.to_string());
            return;
        }
        for segment in key.trim().split(SEP) {
            current = match self.child(current, segment) {
                Some(child) => child,
                None => {
                    let id = self.nodes.len();
                    self.nodes.push(Node {
                        key: segment.to_string(),
                        parent: Some(current),
                        children: Vec::new(),
                        values: Vec::new(),
                    });
                    self.nodes[current].children.push(id);
                    id
                }
            };
        }
        self.nodes[current].values.push(value.to_string());
    }

    fn child(&self, node: usize, key: &str) -> Option<usize> {
        self.nodes[node]
            .children
            .iter()
            .copied()
            .find(|c| self.nodes[*c].key == key)
    }

    fn node(&self, key: &str) -> Option<usize> {
        let mut current = 0;
        if key.is_empty() {
            return Some(current);
        }
        for segment in key.trim().split(SEP) {
            current = self.child(current, segment)?;
        }
        Some(current)
    }

    fn get(&self, key: &str) -> Vec<String> {
        self.node(key)
            .map(|n| self.nodes[n].values.clone())
            .unwrap_or_default()
    }

    fn collect_sub(&self, node: usize, out: &mut Vec<String>) {
        out.extend(self.nodes[node].values.iter().cloned());
        for child in &self.nodes[node].children {
            self.collect_sub(*child, out);
        }
    }

    fn get_sub(&self, key: &str) -> Vec<String> {
        let mut out = Vec::new();
        if let Some(node) = self.node(key) {
            self.collect_sub(node, &mut out);
        }
        out
    }

    fn dir_name(&self, node: usize) -> String {
        let mut keys = Vec::new();
        let mut current = Some(node);
        while let Some(n) = current {
            keys.push(self.nodes[n].key.as_str());
            current = self.nodes[n].parent;
        }
        keys.reverse();
        join(&keys)
    }

    fn actual_children(&self, node: Option<usize>) -> Vec<usize> {
        let Some(node) = node else { return Vec::new() };
        if self.nodes[node].key == TOPLEVEL {
            let parent = self.nodes[node]
                .parent
                .expect("the toplevel node has a parent");
            return self.nodes[parent]
                .children
                .iter()
                .copied()
                .filter(|c| self.nodes[*c].key != TOPLEVEL)
                .collect();
        }
        self.nodes[node].children.clone()
    }

    fn find_in_dirs(
        &self,
        break_early: bool,
        predicate: &dyn Fn(&str) -> bool,
        node: usize,
    ) -> Vec<String> {
        let own = if self.nodes[node].values.iter().any(|v| predicate(v)) {
            vec![self.dir_name(node)]
        } else {
            Vec::new()
        };
        if !own.is_empty() && break_early {
            return own;
        }
        let mut found: Vec<String> = self.nodes[node]
            .children
            .iter()
            .flat_map(|c| self.find_in_dirs(break_early, predicate, *c))
            .collect();
        found.extend(own);
        found
    }

    /// The paths the tree was built from, directories included.
    pub fn source_paths(&self) -> Vec<String> {
        self.original.clone()
    }

    /// The number of files (not directories) in the tree.
    pub fn file_count(&self) -> usize {
        self.inserted.len()
    }

    pub fn subdir_names_in(&self, dir: &str) -> Vec<String> {
        match self.node(strip_trailing_separator(dir)) {
            Some(n) => self.nodes[n]
                .children
                .iter()
                .map(|c| self.nodes[*c].key.clone())
                .filter(|k| k != TOPLEVEL)
                .collect(),
            None => Vec::new(),
        }
    }

    pub fn subdirs_in(&self, dir: &str) -> Vec<String> {
        self.subdir_names_in(dir)
            .iter()
            .map(|name| join(&[dir, name]))
            .collect()
    }

    pub fn dir_in_tree(&self, dir: &str) -> bool {
        self.node(strip_trailing_separator(dir)).is_some()
    }

    pub fn path_in_tree(&self, path: &str) -> bool {
        if path.ends_with(SEP) {
            return self.dir_in_tree(path);
        }
        self.get(strip_trailing_separator(&dirname(path)))
            .iter()
            .any(|p| p == path)
    }

    pub fn files_in(&self, dir: &str, predicate: &dyn Fn(&str) -> bool) -> Vec<String> {
        self.get(&normalize_dir(dir))
            .into_iter()
            .filter(|p| predicate(p))
            .collect()
    }

    pub fn files_under(&self, dir: &str, predicate: &dyn Fn(&str) -> bool) -> Vec<String> {
        self.get_sub(strip_trailing_separator(dir))
            .into_iter()
            .filter(|p| predicate(p))
            .collect()
    }

    pub fn all_files_under(&self, dir: &str) -> Vec<String> {
        self.files_under(dir, &|_| true)
    }

    pub fn dir_with_some_in(&self, dir: &str, predicate: &dyn Fn(&str) -> bool) -> bool {
        self.get(&normalize_dir(dir)).iter().any(|p| predicate(p))
    }

    pub fn dir_with_some_under(&self, dir: &str, predicate: &dyn Fn(&str) -> bool) -> bool {
        self.get_sub(strip_trailing_separator(dir))
            .iter()
            .any(|p| predicate(p))
    }

    pub fn find_all_subdirs_with_some(
        &self,
        dir: &str,
        predicate: &dyn Fn(&str) -> bool,
    ) -> Vec<String> {
        self.actual_children(self.node(strip_trailing_separator(dir)))
            .into_iter()
            .flat_map(|c| self.find_in_dirs(false, predicate, c))
            .collect()
    }

    pub fn find_topmost_subdirs_with_some(
        &self,
        dir: &str,
        predicate: &dyn Fn(&str) -> bool,
    ) -> Vec<String> {
        self.actual_children(self.node(strip_trailing_separator(dir)))
            .into_iter()
            .flat_map(|c| self.find_in_dirs(true, predicate, c))
            .collect()
    }

    pub fn find_direct_subdirs_with_some(
        &self,
        dir: &str,
        predicate: &dyn Fn(&str) -> bool,
    ) -> Vec<String> {
        self.subdirs_in(dir)
            .into_iter()
            .filter(|sub| self.dir_with_some_in(sub, predicate))
            .collect()
    }

    /// V2077's `subtreeFrom`: the files under `dir`, with their first path segment removed.
    pub fn subtree_from(&self, dir: &str) -> FileTree {
        let files: Vec<String> = self
            .all_files_under(dir)
            .iter()
            .map(|p| {
                let rest: Vec<&str> = p.split(SEP).skip(1).collect();
                join(&rest)
            })
            .collect();
        FileTree::from_paths(&files)
    }

    /// V2077's `prunedTreeFrom`: the tree without the files `prune` matches.
    pub fn pruned(&self, prune: &dyn Fn(&str) -> bool) -> FileTree {
        let remaining = self.files_under(ROOT, &|p| !prune(p));
        FileTree::from_paths(&remaining)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn paths_behave_like_node_win32() {
        assert_eq!(normalize("a/b/../c/"), "a\\c\\");
        assert_eq!(normalize(""), ".");
        assert_eq!(join(&["", "x"]), "x");
        assert_eq!(join(&["bin\\x64", "\\"]), "bin\\x64\\");
        assert_eq!(join(&[".", "\\"]), ".\\");
        assert_eq!(dirname("a.reds"), ".");
        assert_eq!(dirname("r6\\scripts\\"), "r6");
        assert_eq!(extname(".gitignore"), "");
        assert_eq!(extname("x.tar.gz"), ".gz");
        assert_eq!(
            move_from_to(
                "red4ext\\plugins\\",
                "red4ext\\plugins\\Mod\\",
                "red4ext\\plugins\\a.dll"
            )
            .1,
            "red4ext\\plugins\\Mod\\a.dll"
        );
    }

    #[test]
    fn toplevel_files_sit_under_the_dot_node() {
        let tree = FileTree::from_paths(&["a.dll".into(), "x\\b.dll".into()]);
        assert_eq!(tree.files_in(ROOT, &|_| true), vec!["a.dll"]);
        assert_eq!(tree.subdir_names_in(ROOT), vec!["x"]);
        let mut dirs = tree.find_all_subdirs_with_some(ROOT, &|p| p.ends_with(".dll"));
        dirs.sort();
        assert_eq!(dirs, vec![".", "x"]);
    }
}
