#!/usr/bin/perl
# 扫安卓界面代码里「底色画刷 → 前景画刷」的搭配：遇到 Foreground=…BrushX 时，往回在 12 行内找最近的 Background=…BrushY。
# 只认 ASCII 标识符，按字节处理。用法：pair-scan.pl <目录或文件>...
use strict;
use warnings;

my %pairs;
my %where;
for my $path (@ARGV) {
    my @files = -d $path ? glob("$path/*.cs") : ($path);
    for my $file (@files) {
        open(my $h, '<:raw', $file) or next;
        my @lines = <$h>;
        close $h;
        for my $i (0 .. $#lines) {
            next unless $lines[$i] =~ /Foreground\s*=\s*[\w.]*Brush(\w+)/;
            my $fg = $1;
            my $bg = '(none)';
            for my $j (reverse(($i - 12 < 0 ? 0 : $i - 12) .. $i - 1)) {
                if ($lines[$j] =~ /Background\s*=\s*[\w.]*Brush(\w+)/) { $bg = $1; last; }
            }
            my $k = "$bg -> $fg";
            $pairs{$k}++;
            $where{$k}{"$file:" . ($i + 1)} = 1;
        }
    }
}
for my $k (sort { $pairs{$b} <=> $pairs{$a} || $a cmp $b } keys %pairs) {
    printf "%4d  %s\n", $pairs{$k}, $k;
}
