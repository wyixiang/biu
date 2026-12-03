package net.personaltunnel.app;

import java.text.Normalizer;
import java.util.regex.Pattern;

enum NodeRegion {
    ALL("全部"), JAPAN("只看日本"), US("只看美国");

    private static final Pattern JAPAN_NAME = regionPattern(
        "🇯🇵|日本|东京|東京|大阪|名古屋|福冈|福岡|札幌|横滨|横浜|" +
        "(?<![a-z])(?:jp\\d*|japan|tokyo|osaka|nagoya|fukuoka|sapporo|yokohama)(?![a-z])");
    private static final Pattern US_NAME = regionPattern(
        "🇺🇸|美国|美國|美西|美东|美東|洛杉矶|洛杉磯|纽约|紐約|旧金山|舊金山|三藩市|圣何塞|聖何塞|" +
        "西雅图|西雅圖|芝加哥|达拉斯|達拉斯|迈阿密|邁阿密|拉斯维加斯|拉斯維加斯|亚特兰大|亞特蘭大|" +
        "(?<![a-z])(?:usa?\\d*|united[\\s_-]+states|los[\\s_-]*angeles|new[\\s_-]*york|" +
        "san[\\s_-]*francisco|san[\\s_-]*jose|seattle|chicago|dallas|miami|las[\\s_-]*vegas|atlanta|lax|nyc|sfo|sjc)(?![a-z])");

    final String label;

    NodeRegion(String label) { this.label = label; }

    static NodeRegion fromPreference(String value) {
        return "JAPAN".equals(value) ? JAPAN : "US".equals(value) ? US : ALL;
    }

    boolean matches(String name) {
        if (this == ALL) return true;
        String label = Normalizer.normalize(name, Normalizer.Form.NFKC);
        boolean japan = JAPAN_NAME.matcher(label).find();
        boolean us = US_NAME.matcher(label).find();
        return this == JAPAN ? japan && !us : us && !japan;
    }

    private static Pattern regionPattern(String expression) {
        return Pattern.compile(expression, Pattern.CASE_INSENSITIVE | Pattern.UNICODE_CASE);
    }
}
