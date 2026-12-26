// 檔案系統的小查詢：fcntl 是可變參數函式，C# 在 Apple 晶片上不能直接呼叫。任何執行緒。
#import <Foundation/Foundation.h>
#include <errno.h>
#include <fcntl.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <unistd.h>
#include "MacShell.h"

int32_t ms_fd_open(const char *path, int32_t *missing) {
  int fd = open(path, O_RDONLY | O_CLOEXEC | O_NONBLOCK);
  *missing = fd < 0 && (errno == ENOENT || errno == ENOTDIR);
  return fd;
}

int32_t ms_fd_path(int32_t fd, char *buffer) {
  return fcntl(fd, F_GETPATH, buffer) == 0;
}

int32_t ms_fd_stat(int32_t fd, int32_t *directory, int64_t *links, int64_t *size, double *modified, uint64_t *device, uint64_t *inode) {
  struct stat s;
  if (fstat(fd, &s) != 0) return 0;
  // 只認一般的檔與資料夾：管道、裝置、socket 都不算
  if (!S_ISREG(s.st_mode) && !S_ISDIR(s.st_mode)) return 0;
  *directory = S_ISDIR(s.st_mode);
  *links = s.st_nlink;
  *size = s.st_size;
  *modified = s.st_mtimespec.tv_sec + s.st_mtimespec.tv_nsec / 1e9;
  *device = (uint64_t)s.st_dev;
  *inode = s.st_ino;
  return 1;
}

int32_t ms_volume_kind(const char *path) {
  struct statfs s;
  if (statfs(path, &s) != 0) return errno == ENOENT || errno == ENOTDIR ? 0 : -1;
  return (s.f_flags & MNT_LOCAL) ? 1 : 2;
}
