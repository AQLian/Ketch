package com.ketch.internal.database

import android.content.Context
import androidx.room.Room

internal object DatabaseInstance {

    @Volatile
    private var INSTANCE: DownloadDatabase? = null

    fun getInstance(context: Context): DownloadDatabase {
        if (INSTANCE == null) {
            synchronized(DownloadDatabase::class) {
                if (INSTANCE == null) {
                    INSTANCE = buildRoomDB(context)
                }
            }
        }
        return INSTANCE!!
    }

    private fun buildRoomDB(context: Context) =
        Room.databaseBuilder(
            context.applicationContext,
            DownloadDatabase::class.java,
            "ketch_downloader"
        ).addMigrations(object : androidx.room.migration.Migration(1, 2) {
            override fun migrate(database: androidx.sqlite.db.SupportSQLiteDatabase) {
                database.execSQL("ALTER TABLE downloads ADD COLUMN supportPauseResume INTEGER NOT NULL DEFAULT 1")
                database.execSQL("ALTER TABLE downloads ADD COLUMN expectedLength INTEGER")
                database.execSQL("ALTER TABLE downloads ADD COLUMN expectedMd5 TEXT")
                database.execSQL("ALTER TABLE downloads ADD COLUMN expectedSha256 TEXT")
            }
        }, object : androidx.room.migration.Migration(2, 3) {
            override fun migrate(database: androidx.sqlite.db.SupportSQLiteDatabase) {
                database.execSQL("ALTER TABLE downloads ADD COLUMN remoteLastModified TEXT")
                database.execSQL("ALTER TABLE downloads ADD COLUMN responseDate TEXT")
            }
        }).fallbackToDestructiveMigration().build()
}
