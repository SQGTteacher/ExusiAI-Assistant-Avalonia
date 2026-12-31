'use strict';
// r81: 只在测试自有随机工作区内创建真实 NTFS 链接；不接收外部目录，不删除任何东西。
const fs = require('fs');
const [kind, link, target] = process.argv.slice(2);
if (!link || !target || !['file','junction'].includes(kind)) {
  console.error('usage: node create-owned-link.cjs <file|junction> <link> <target>');
  process.exit(2);
}
fs.symlinkSync(target, link, kind);
process.stdout.write('created ' + kind + ' ' + link + ' -> ' + target + '\n');
